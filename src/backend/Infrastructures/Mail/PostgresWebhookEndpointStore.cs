using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Endpoint administration through restricted functions in the tenant role and its scope.</summary>
public sealed class PostgresWebhookEndpointStore(TenantDatabase database) : IWebhookEndpointStore
{
    public Task<IReadOnlyList<WebhookEndpoint>> ListAsync(MembershipActor actor, CancellationToken ct) =>
        RunAsync<IReadOnlyList<WebhookEndpoint>>(actor, "SELECT * FROM rystem_webhook_list(@tenant,@actor,@version)", _ => { },
            async reader =>
            {
                var found = new List<WebhookEndpoint>();
                while (await reader.ReadAsync(ct))
                    found.Add(new(reader.GetGuid(0), reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetFieldValue<string[]>(2), reader.GetBoolean(3), reader.GetString(4),
                        Text(reader, 5), reader.GetInt64(6), reader.GetFieldValue<DateTimeOffset>(7),
                        reader.GetFieldValue<DateTimeOffset>(8), Time(reader, 9), Time(reader, 10), Time(reader, 11),
                        Text(reader, 12), reader.IsDBNull(13) ? null : reader.GetInt32(13), Time(reader, 14), reader.GetInt64(15),
                        reader.GetBoolean(16)));
                return found;
            }, ct);

    public Task<WebhookOutcome> CreateAsync(MembershipActor actor, NewWebhookEndpoint endpoint, CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_create(@tenant,@actor,@version,@id,@url,@types,@recipient,@secret,@key,@envelope)",
            command =>
            {
                command.Parameters.AddWithValue("id", endpoint.Id);
                command.Parameters.AddWithValue("url", endpoint.Url);
                AddTypes(command, endpoint.Types);
                command.Parameters.AddWithValue("recipient", endpoint.IncludeRecipient);
                AddSecret(command, endpoint.SecretId, endpoint.Secret);
            }, ct);

    public Task<WebhookOutcome> UpdateAsync(MembershipActor actor, Guid id, string url, IReadOnlyList<string>? types,
        bool includeRecipient, long expectedVersion, CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_update(@tenant,@actor,@version,@id,@url,@types,@recipient,@expected)", command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("url", url);
            AddTypes(command, types);
            command.Parameters.AddWithValue("recipient", includeRecipient);
            command.Parameters.AddWithValue("expected", expectedVersion);
        }, ct);

    public Task<WebhookOutcome> SetEnabledAsync(MembershipActor actor, Guid id, bool enabled, long expectedVersion,
        CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_set_enabled(@tenant,@actor,@version,@id,@enabled,@expected)", command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("enabled", enabled);
            command.Parameters.AddWithValue("expected", expectedVersion);
        }, ct);

    public Task<WebhookOutcome> DeleteAsync(MembershipActor actor, Guid id, long expectedVersion, CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_delete(@tenant,@actor,@version,@id,@expected)", command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("expected", expectedVersion);
        }, ct);

    public Task<WebhookOutcome> TestAsync(MembershipActor actor, Guid id, Guid eventId, CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_test(@tenant,@actor,@version,@id,@event)", command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("event", eventId);
        }, ct);

    public Task<WebhookOutcome> RotateAsync(MembershipActor actor, Guid id, Guid secretId, ProtectedWebhookSecret secret,
        int overlapHours, long expectedVersion, CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_rotate(@tenant,@actor,@version,@id,@secret,@key,@envelope,@overlap,@expected)",
            command =>
            {
                command.Parameters.AddWithValue("id", id);
                AddSecret(command, secretId, secret);
                command.Parameters.AddWithValue("overlap", overlapHours);
                command.Parameters.AddWithValue("expected", expectedVersion);
            }, ct);

    public Task<IReadOnlyList<WebhookDelivery>> DeliveriesAsync(MembershipActor actor, Guid id, string? state, Guid? before,
        int limit, CancellationToken ct) =>
        RunAsync<IReadOnlyList<WebhookDelivery>>(actor,
            "SELECT * FROM rystem_webhook_deliveries(@tenant,@actor,@version,@id,@state,@before,@limit)", command =>
            {
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("state", NpgsqlDbType.Text, (object?)state ?? DBNull.Value);
                command.Parameters.AddWithValue("before", NpgsqlDbType.Uuid, (object?)before ?? DBNull.Value);
                command.Parameters.AddWithValue("limit", limit);
            }, async reader =>
            {
                var found = new List<WebhookDelivery>();
                while (await reader.ReadAsync(ct))
                    found.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                        reader.GetInt32(4), reader.GetBoolean(5), reader.GetFieldValue<DateTimeOffset>(6), Time(reader, 7),
                        Time(reader, 8), History(reader.GetString(9))));
                return found;
            }, ct);

    public Task<WebhookOutcome> RedeliverAsync(MembershipActor actor, Guid id, Guid deliveryId, CancellationToken ct) =>
        ChangeAsync(actor, "rystem_webhook_redeliver(@tenant,@actor,@version,@id,@delivery)", command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("delivery", deliveryId);
        }, ct);

    public Task<(WebhookOutcome Outcome, int Queued)> ReplayAsync(MembershipActor actor, Guid id, DateTimeOffset from,
        DateTimeOffset to, IReadOnlyList<string>? types, Guid replayId, CancellationToken ct) =>
        RunAsync(actor, "SELECT * FROM rystem_webhook_replay(@tenant,@actor,@version,@id,@from,@to,@types,@replay)", command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("from", from.ToUniversalTime());
            command.Parameters.AddWithValue("to", to.ToUniversalTime());
            AddTypes(command, types);
            command.Parameters.AddWithValue("replay", replayId);
        }, async reader => await reader.ReadAsync(ct)
            ? (Outcome(reader.GetInt32(0)), reader.GetInt32(1))
            : throw new InvalidOperationException("Webhook replay result unavailable."), ct);

    private Task<WebhookOutcome> ChangeAsync(MembershipActor actor, string call, Action<NpgsqlCommand> add,
        CancellationToken ct) =>
        RunAsync(actor, "SELECT " + call, add, async reader => await reader.ReadAsync(ct)
            ? Outcome(reader.GetInt32(0))
            : throw new InvalidOperationException("Webhook result unavailable."), ct);

    private async Task<T> RunAsync<T>(MembershipActor actor, string sql, Action<NpgsqlCommand> add,
        Func<NpgsqlDataReader, Task<T>> read, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        T result;
        await using (var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction))
        {
            TransportSql.AddActor(command, actor);
            add(command);
            await using var reader = await command.ExecuteReaderAsync(ct);
            result = await read(reader);
        }
        await scope.Transaction.CommitAsync(ct);
        return result;
    }

    private static void AddTypes(NpgsqlCommand command, IReadOnlyList<string>? types) =>
        command.Parameters.AddWithValue("types", NpgsqlDbType.Array | NpgsqlDbType.Text,
            (object?)types?.ToArray() ?? DBNull.Value);

    private static void AddSecret(NpgsqlCommand command, Guid secretId, ProtectedWebhookSecret secret)
    {
        command.Parameters.AddWithValue("secret", secretId);
        command.Parameters.AddWithValue("key", secret.KeyId);
        command.Parameters.AddWithValue("envelope", secret.Envelope);
    }

    private static string? Text(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private static DateTimeOffset? Time(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetFieldValue<DateTimeOffset>(index);

    private static List<WebhookAttempt> History(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(x => new WebhookAttempt(x.GetProperty("number").GetInt32(),
            x.GetProperty("at").GetDateTimeOffset(),
            x.GetProperty("statusCode") is { ValueKind: JsonValueKind.Number } status ? status.GetInt32() : null,
            x.GetProperty("durationMs").GetInt32(), x.GetProperty("failure").GetString())).ToList();
    }

    private static WebhookOutcome Outcome(int status) => status switch
    {
        0 => WebhookOutcome.Done, 1 => WebhookOutcome.Forbidden, 2 => WebhookOutcome.Conflict, 4 => WebhookOutcome.Limit,
        5 => WebhookOutcome.Invalid, 7 => WebhookOutcome.NotFound, 8 => WebhookOutcome.TooMany, 9 => WebhookOutcome.Inactive,
        10 => WebhookOutcome.Busy, 12 => WebhookOutcome.TooLarge, 13 => WebhookOutcome.ReplayQuota,
        _ => throw new InvalidOperationException("Unsupported webhook result.")
    };
}
