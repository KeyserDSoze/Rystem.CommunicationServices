using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Messages and test sends, through restricted functions in the tenant role and its scope.</summary>
public sealed class PostgresMessageQueryStore(TenantDatabase database) : IMessageQueryStore, IPortalTestSendStore
{
    public async Task<MessagePage> ListAsync(MembershipActor actor, MessageFilter filter, CancellationToken ct)
    {
        // One more than asked says whether another page exists.
        var found = await QueryAsync(actor, null, filter with { Limit = filter.Limit + 1 }, ct);
        if (found.Count <= filter.Limit) return new(found, null);
        found.RemoveAt(found.Count - 1);
        return new(found, found[^1].Id);
    }

    public async Task<MessageView?> ReadAsync(MembershipActor actor, Guid messageId, CancellationToken ct) =>
        (await QueryAsync(actor, messageId, new(null, null, null, null, null, 1), ct)).SingleOrDefault();

    public async Task<TestSender> SenderAsync(MembershipActor actor, Guid senderId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_admin_test_sender(@tenant, @actor, @version, @sender)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("sender", senderId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(TestSendStatus.Forbidden);
        return reader.GetInt32(0) switch
        {
            0 => new(TestSendStatus.Enqueued, reader.GetString(1)),
            2 => new(TestSendStatus.SenderNotReady),
            _ => new(TestSendStatus.Forbidden)
        };
    }

    public async Task<SendingPrecheck?> PrecheckAsync(MembershipActor actor, Guid senderId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        // A portal test has one recipient.
        await using var command = new NpgsqlCommand(
            "SELECT * FROM rystem_admin_content_precheck(@tenant, @actor, @version, @sender, 1)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("sender", senderId);
        return await ContentSql.PrecheckAsync(command, ct);
    }

    public async Task ContentRefusedAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT rystem_admin_content_refused(@tenant, @actor, @version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        await command.ExecuteNonQueryAsync(ct);
        await scope.Transaction.CommitAsync(ct);
    }

    public async Task<TestSendResult> EnqueueAsync(MembershipActor actor, EmailSubmission submission, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT * FROM rystem_admin_outbox_test_enqueue(@tenant, @actor, @version, @sender, @address, @idempotency,
                @fingerprint, @recipient, @subject, @text)
            """, scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("sender", submission.SenderId);
        command.Parameters.AddWithValue("address", submission.From);
        command.Parameters.AddWithValue("idempotency", submission.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint", submission.CopyFingerprint());
        command.Parameters.AddWithValue("recipient", submission.Recipients[0]);
        command.Parameters.AddWithValue("subject", submission.Subject);
        command.Parameters.AddWithValue("text", submission.TextBody!);
        int status;
        Guid? message = null;
        TimeSpan? retry = null;
        NpgsqlDataReader opened;
        try { opened = await ContentSql.ExecuteAsync(command, submission, ct); }
        catch (PostgresException ex) when (ex.SqlState == ContentSql.SenderRenamed)
        { return new(TestSendStatus.ContentUnchecked); }
        catch (PostgresException ex) when (ex.SqlState == PostgresEmailOutboxStore.SubscriptionInactive)
        { return new(TestSendStatus.SubscriptionInactive); }
        catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived)
        { return new(TestSendStatus.ServiceArchived); }
        catch (PostgresException ex) when (SendingSql.Refusal(ex) is { } refusal)
        { return new(TestSendStatus.SendingRefused, Refusal: refusal); }
        await using (var reader = opened)
        {
            if (!await reader.ReadAsync(ct)) return new(TestSendStatus.Forbidden);
            status = reader.GetInt32(0);
            if (!reader.IsDBNull(1)) message = reader.GetGuid(1);
            if (!reader.IsDBNull(2)) retry = TimeSpan.FromSeconds(Math.Max(1, reader.GetInt32(2)));
        }
        if (status == 0) await scope.Transaction.CommitAsync(ct);
        return new(status switch
        {
            0 => TestSendStatus.Enqueued,
            2 => TestSendStatus.SenderNotReady,
            3 => TestSendStatus.TransportNotConfigured,
            4 => TestSendStatus.RecipientSuppressed,
            5 => TestSendStatus.SendingOnHold,
            6 => TestSendStatus.LimitReached,
            7 => TestSendStatus.Throttled,
            8 => TestSendStatus.CapacityExceeded,
            9 => TestSendStatus.RecipientInvalid,
            15 => TestSendStatus.SenderDomainNotReady,
            _ => TestSendStatus.Forbidden
        }, message, retry);
    }

    private async Task<List<MessageView>> QueryAsync(MembershipActor actor, Guid? message, MessageFilter filter,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT * FROM rystem_admin_message_list(@tenant, @actor, @version, @message, @state, @sender, @from, @to, @after, @limit,
                @service)
            """, scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        Optional(command, "message", NpgsqlDbType.Uuid, message);
        Optional(command, "state", NpgsqlDbType.Text, filter.State);
        Optional(command, "sender", NpgsqlDbType.Uuid, filter.SenderId);
        Optional(command, "from", NpgsqlDbType.TimestampTz, filter.From?.ToUniversalTime());
        Optional(command, "to", NpgsqlDbType.TimestampTz, filter.To?.ToUniversalTime());
        Optional(command, "after", NpgsqlDbType.Uuid, filter.After);
        command.Parameters.AddWithValue("limit", filter.Limit);
        Optional(command, "service", NpgsqlDbType.Uuid, filter.ServiceId);
        var found = new List<MessageView>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            found.Add(new(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetGuid(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetBoolean(9),
                Parse<MessageRecipient>(reader.GetString(10)), Parse<MessageDelivery>(reader.GetString(11)))
            { ServiceId = reader.GetGuid(12) });
        return found;
    }

    private static T[] Parse<T>(string json) => JsonSerializer.Deserialize<T[]>(json, JsonSerializerOptions.Web) ?? [];

    private static void Optional(NpgsqlCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
}
