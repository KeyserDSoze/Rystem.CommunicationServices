using System.Data;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresOutboxStatusStore(NpgsqlDataSource dataSource) : IOutboxStatusStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresOutboxStatusStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct = default)
    {
        validated = false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var auth = await authSource.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection,ct);
        var admin = await RuntimeDatabaseGuard.IdentityAsync(auth,ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (identity.Role == admin.Role || identity.Role == scoped.Role ||
            identity.Database != admin.Database || identity.Schema != admin.Schema ||
            identity.Database != scoped.Database || identity.Schema != scoped.Schema)
            throw new InvalidOperationException("Outbox status requires a distinct role in the same database/schema.");
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
                AND NOT has_schema_privilege(current_user,current_schema(),'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid)
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname=current_schema() AND c.relkind IN ('r','p','v','m','f','S')
                    AND (pg_has_role(current_user,c.relowner,'MEMBER')
                        OR CASE WHEN c.relkind='S' THEN has_sequence_privilege(current_user,c.oid,'USAGE,SELECT,UPDATE')
                            ELSE has_table_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                                OR has_any_column_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,REFERENCES') END))
                AND (SELECT count(*)=3 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND p.pronargs=CASE p.proname WHEN 'rystem_api_key_outbox_events' THEN 5 ELSE 3 END),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname IN ('rystem_api_key_outbox_status',
                        'rystem_api_key_outbox_recipients','rystem_api_key_outbox_events'))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname NOT IN ('rystem_api_key_outbox_status',
                        'rystem_api_key_outbox_recipients','rystem_api_key_outbox_events')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Outbox status role requires only the restricted status functions and no table privileges.");
        validated = true;
    }

    public async Task<OutboxMessageStatus?> ReadAsync(Guid tenantId,Guid keyId,Guid messageId,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox status database role has not been validated.");
        if (tenantId==Guid.Empty || keyId==Guid.Empty || messageId==Guid.Empty) return null;
        // One snapshot, so that the message and its recipients agree.
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        var found=await MessageAsync(Command(connection,transaction,
            "SELECT * FROM rystem_api_key_outbox_status(@tenant,@key,@message)",tenantId,keyId,messageId),ct);
        if (found is null) return null;
        await using var command=Command(connection,transaction,
            "SELECT * FROM rystem_api_key_outbox_recipients(@tenant,@key,@message)",tenantId,keyId,messageId);
        await using var reader=await command.ExecuteReaderAsync(ct);
        var recipients=new List<OutboxRecipientStatus>();
        TransportKind? transport=null;
        while (await reader.ReadAsync(ct))
        {
            transport??=(TransportKind)reader.GetInt16(1);
            recipients.Add(new(reader.GetInt32(0),reader.GetString(2),reader.GetInt32(3),
                reader.IsDBNull(4)?null:reader.GetInt32(4),reader.IsDBNull(5)?null:reader.GetString(5),
                reader.IsDBNull(6)?null:reader.GetString(6),reader.GetFieldValue<DateTimeOffset>(7)));
        }
        return found with { Transport=transport,Recipients=recipients };
    }

    public async Task<IReadOnlyList<MailEvent>?> ReadEventsAsync(Guid tenantId,Guid keyId,Guid messageId,int after,int limit,
        CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox status database role has not been validated.");
        if (tenantId==Guid.Empty || keyId==Guid.Empty || messageId==Guid.Empty) return null;
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
        // A message without events and a message of somebody else must not look alike.
        if (await MessageAsync(Command(connection,transaction,
            "SELECT * FROM rystem_api_key_outbox_status(@tenant,@key,@message)",tenantId,keyId,messageId),ct) is null) return null;
        await using var command=Command(connection,transaction,
            "SELECT * FROM rystem_api_key_outbox_events(@tenant,@key,@message,@after,@limit)",tenantId,keyId,messageId);
        command.Parameters.AddWithValue("after",after);
        command.Parameters.AddWithValue("limit",limit);
        return await PostgresMailEventReader.ReadAsync(command,tenantId,messageId,ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection,NpgsqlTransaction transaction,string sql,
        Guid tenantId,Guid keyId,Guid messageId)
    {
        var command=new NpgsqlCommand(sql,connection,transaction);
        command.Parameters.AddWithValue("tenant",tenantId);
        command.Parameters.AddWithValue("key",keyId);
        command.Parameters.AddWithValue("message",messageId);
        return command;
    }

    private static async Task<OutboxMessageStatus?> MessageAsync(NpgsqlCommand prepared,CancellationToken ct)
    {
        await using var command=prepared;
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var state=reader.GetString(1) switch
        {
            "pending" => OutboxMessageState.Pending,
            "leased" => OutboxMessageState.Leased,
            "handing_off" => OutboxMessageState.HandingOff,
            "sent" => OutboxMessageState.AcceptedByTransport,
            "failed" => OutboxMessageState.Failed,
            "uncertain" => OutboxMessageState.Uncertain,
            _ => throw new InvalidOperationException("Unsupported outbox state.")
        };
        OutboxMessageFailure? failure=reader.IsDBNull(5)?null:reader.GetString(5) switch
        {
            "retry_exhausted" => OutboxMessageFailure.RetryExhausted,
            "handoff_unknown" => OutboxMessageFailure.HandoffUnknown,
            "authorization_denied" => OutboxMessageFailure.AuthorizationDenied,
            "permanent_failure" => OutboxMessageFailure.PermanentFailure,
            "recipient_suppressed" => OutboxMessageFailure.RecipientSuppressed,
            "expired" => OutboxMessageFailure.Expired,
            "attachment_rejected" => OutboxMessageFailure.AttachmentRejected,
            "message_too_large" => OutboxMessageFailure.MessageTooLarge,
            _ => throw new InvalidOperationException("Unsupported outbox failure code.")
        };
        return new(reader.GetGuid(0),state,reader.GetInt32(2),reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4)?null:reader.GetFieldValue<DateTimeOffset>(4),failure,reader.GetInt32(6),reader.GetInt32(7));
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
