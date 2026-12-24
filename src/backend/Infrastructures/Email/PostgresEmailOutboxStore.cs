using Npgsql;
using Rystem.CommunicationServices.Domains.Email;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresEmailOutboxStore(NpgsqlDataSource dataSource) : IEmailOutboxStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresEmailOutboxStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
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
            throw new InvalidOperationException("Outbox enqueue requires a distinct role in the same database/schema.");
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
                AND (SELECT count(*)=1 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND p.pronargs=21),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname='rystem_api_key_outbox_enqueue')
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname<>'rystem_api_key_outbox_enqueue'
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Outbox enqueue role requires only the restricted outbox enqueue function and no table privileges.");
        validated = true;
    }

    public async Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence,EmailSubmission submission,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        if (fence.SenderId!=submission.SenderId || !string.Equals(fence.Address,submission.From,StringComparison.Ordinal))
            return new(OutboxEnqueueStatus.Denied);
        await using var command = source.CreateCommand("""
            SELECT * FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,@address,@name,@tv,@sv,@dv,@group,@gv,
                @idempotency,@fingerprint,@recipients,@subject,@body,@html,@fingerprint_version,
                @to_count,@cc_count,@reply_to)
            """);
        command.Parameters.AddWithValue("tenant",fence.TenantId);
        command.Parameters.AddWithValue("key",fence.KeyId);
        command.Parameters.AddWithValue("sender",fence.SenderId);
        command.Parameters.AddWithValue("domain",fence.DomainId);
        command.Parameters.AddWithValue("address",fence.Address);
        command.Parameters.AddWithValue("name",fence.DomainName);
        command.Parameters.AddWithValue("tv",fence.TenantVersion);
        command.Parameters.AddWithValue("sv",fence.SenderVersion);
        command.Parameters.AddWithValue("dv",fence.DomainVersion);
        command.Parameters.AddWithValue("group",NpgsqlDbType.Uuid,(object?)fence.GroupId ?? DBNull.Value);
        command.Parameters.AddWithValue("gv",NpgsqlDbType.Bigint,(object?)fence.GroupVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("idempotency",submission.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
        command.Parameters.AddWithValue("recipients",NpgsqlDbType.Array | NpgsqlDbType.Text,submission.EnvelopeRecipients.ToArray());
        command.Parameters.AddWithValue("subject",submission.Subject);
        command.Parameters.AddWithValue("body",NpgsqlDbType.Text,(object?)submission.TextBody ?? DBNull.Value);
        command.Parameters.AddWithValue("html",NpgsqlDbType.Text,(object?)submission.HtmlBody ?? DBNull.Value);
        command.Parameters.AddWithValue("fingerprint_version",submission.FingerprintVersionNumber);
        // Address roles are stored only for v3; null means that every recipient is To.
        var addressed=submission.FingerprintVersionNumber==3;
        command.Parameters.AddWithValue("to_count",NpgsqlDbType.Integer,addressed?submission.Recipients.Count:DBNull.Value);
        command.Parameters.AddWithValue("cc_count",NpgsqlDbType.Integer,addressed?submission.Cc.Count:DBNull.Value);
        command.Parameters.AddWithValue("reply_to",NpgsqlDbType.Array | NpgsqlDbType.Text,
            submission.ReplyTo.Count>0?submission.ReplyTo.ToArray():DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(OutboxEnqueueStatus.Denied);
        var status = reader.GetInt32(0);
        return status switch
        {
            1 or 2 when !reader.IsDBNull(1) => new(status==1 ? OutboxEnqueueStatus.Enqueued : OutboxEnqueueStatus.Duplicate,reader.GetGuid(1)),
            3 => new(OutboxEnqueueStatus.Conflict),
            4 => new(OutboxEnqueueStatus.Throttled),
            5 => new(OutboxEnqueueStatus.CapacityExceeded),
            6 => new(OutboxEnqueueStatus.RecipientSuppressed),
            7 => new(OutboxEnqueueStatus.TransportNotConfigured),
            _ => new(OutboxEnqueueStatus.Denied)
        };
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
