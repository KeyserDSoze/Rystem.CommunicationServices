using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The dispatcher's capability: four functions and no table (ADR 0281).</summary>
public sealed class PostgresWebhookDeliveryStore(NpgsqlDataSource dataSource) : IWebhookDeliveryStore, IAsyncDisposable
{
    private static readonly string[] Granted =
        ["rystem_webhook_claim()/2", "rystem_webhook_complete()/7", "rystem_webhook_postpone()/4", "rystem_webhook_backlog()/0"];

    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresWebhookDeliveryStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }

    /// <summary>A role of its own, in the same database and schema as the others, holding exactly its grants.</summary>
    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct = default)
    {
        await using (var connection = await source.OpenConnectionAsync(ct))
        await using (var auth = await authSource.OpenConnectionAsync(ct))
        {
            var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
            var admin = await RuntimeDatabaseGuard.IdentityAsync(auth, ct);
            var scoped = await tenant.IdentityAsync(ct);
            if (identity.Role == admin.Role || identity.Role == scoped.Role ||
                identity.Database != admin.Database || identity.Schema != admin.Schema ||
                identity.Database != scoped.Database || identity.Schema != scoped.Schema)
                throw new InvalidOperationException("Webhook dispatch requires a distinct role in the same database/schema.");
        }
        await PostgresMailRoleGuard.ValidateAsync(source, Granted,
            "The webhook dispatch role (PostgresWebhookDispatch) does not have exactly its grants.", ct);
    }

    public async Task<IReadOnlyList<ClaimedWebhook>> ClaimAsync(TimeSpan lease, int limit, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_webhook_claim(@lease,@limit)");
        command.Parameters.AddWithValue("lease", (int)lease.TotalSeconds);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var claimed = new List<ClaimedWebhook>();
        while (await reader.ReadAsync(ct))
        {
            var tenant = reader.GetGuid(0);
            var eventId = reader.GetGuid(6);
            var type = reader.GetString(7);
            var occurred = reader.GetFieldValue<DateTimeOffset>(8);
            var mail = type == WebhookTestPayload.Type ? null : new MailEvent(eventId,
                MailEventTypes.Parse(type) ?? throw new InvalidOperationException("Unsupported mail event type."), occurred, tenant,
                reader.GetGuid(9), reader.GetInt32(11), Number(reader, 10),
                reader.IsDBNull(12) ? null : (TransportKind)reader.GetInt16(12), Number(reader, 13), Number(reader, 14),
                Text(reader, 15), Text(reader, 16));
            List<WebhookSigningSecret> secrets =
                [new(reader.GetGuid(18), new(reader.GetString(19), reader.GetFieldValue<byte[]>(20)))];
            if (!reader.IsDBNull(21))
                secrets.Add(new(reader.GetGuid(21), new(reader.GetString(22), reader.GetFieldValue<byte[]>(23))));
            claimed.Add(new(tenant, reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4),
                reader.GetInt32(5), eventId, type, occurred, mail, Text(reader, 17), secrets));
        }
        return claimed;
    }

    public async Task<WebhookRecorded> CompleteAsync(ClaimedWebhook claimed, int? statusCode, TimeSpan duration,
        WebhookFailure? failure, TimeSpan? nextAttempt, CancellationToken ct)
    {
        await using var command = source.CreateCommand(
            "SELECT rystem_webhook_complete(@tenant,@delivery,@lease,@status,@duration,@failure,@next)");
        AddLease(command, claimed);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Integer, (object?)statusCode ?? DBNull.Value);
        command.Parameters.AddWithValue("duration", (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue));
        command.Parameters.AddWithValue("failure", NpgsqlDbType.Text,
            (object?)failure?.ToString().ToLowerInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("next", NpgsqlDbType.Double, (object?)nextAttempt?.TotalSeconds ?? DBNull.Value);
        return (WebhookRecorded)(int)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task PostponeAsync(ClaimedWebhook claimed, TimeSpan delay, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_webhook_postpone(@tenant,@delivery,@lease,@delay)");
        AddLease(command, claimed);
        command.Parameters.AddWithValue("delay", delay.TotalSeconds);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> BacklogAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_webhook_backlog()");
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();

    private static void AddLease(NpgsqlCommand command, ClaimedWebhook claimed)
    {
        command.Parameters.AddWithValue("tenant", claimed.TenantId);
        command.Parameters.AddWithValue("delivery", claimed.DeliveryId);
        command.Parameters.AddWithValue("lease", claimed.LeaseToken);
    }

    private static int? Number(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);

    private static string? Text(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
}
