using Npgsql;
using Rystem.CommunicationServices.Domains.Email;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresOutboxWorkerStore(NpgsqlDataSource dataSource) : IOutboxWorkerStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresOutboxWorkerStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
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
            throw new InvalidOperationException("Outbox worker requires a distinct role in the same database/schema.");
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
                    AND ((p.proname='rystem_api_key_outbox_worker_claim' AND p.pronargs=0)
                        OR (p.proname='rystem_api_key_outbox_worker_begin' AND p.pronargs=6 AND p.prorettype='uuid'::regtype)
                        OR (p.proname='rystem_api_key_outbox_worker_complete' AND p.pronargs=4))),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname IN ('rystem_api_key_outbox_worker_claim','rystem_api_key_outbox_worker_begin','rystem_api_key_outbox_worker_complete'))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname NOT IN ('rystem_api_key_outbox_worker_claim','rystem_api_key_outbox_worker_begin','rystem_api_key_outbox_worker_complete')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Outbox worker role requires only the restricted outbox worker functions and no table privileges.");
        validated = true;
    }

    public async Task<OutboxLease?> ClaimAsync(CancellationToken ct)
    {
        EnsureValidated();
        OutboxLeaseReference reference;
        OutboxLease? lease=null;
        await using (var command=source.CreateCommand("SELECT * FROM rystem_api_key_outbox_worker_claim()"))
        await using (var reader=await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            reference=new(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2));
            var fence=new ApiKeySendFence(reference.TenantId,reader.GetGuid(5),reader.GetGuid(6),reader.GetGuid(7),
                reader.GetString(8),reader.GetString(9),reader.GetInt64(10),reader.GetInt64(11),reader.GetInt64(12),
                reader.IsDBNull(13)?null:reader.GetGuid(13),reader.IsDBNull(14)?null:reader.GetInt64(14));
            var recipients=reader.GetFieldValue<string[]>(17);
            var subject=reader.GetString(18);
            var body=reader.IsDBNull(19)?null:reader.GetString(19);
            var html=reader.IsDBNull(20)?null:reader.GetString(20);
            var toCount=reader.IsDBNull(21)?recipients.Length:reader.GetInt32(21);
            var ccCount=reader.IsDBNull(22)?0:reader.GetInt32(22);
            var replyTo=reader.IsDBNull(23)?[]:reader.GetFieldValue<string[]>(23);
            var name=reader.IsDBNull(24)?null:reader.GetString(24);
            var submission=toCount>=0 && ccCount>=0 && toCount<=recipients.Length-ccCount
                ?EmailSubmission.TryCreate(fence.SenderId,fence.Address,recipients[..toCount],subject,body,html,reader.GetString(15),
                    recipients[toCount..(toCount+ccCount)],recipients[(toCount+ccCount)..],replyTo)
                :null;
            if (submission is not null && string.Equals(submission.From,fence.Address,StringComparison.Ordinal) &&
                string.Equals(name,SenderDisplayName.Normalize(name),StringComparison.Ordinal) &&
                submission.EnvelopeRecipients.SequenceEqual(recipients,StringComparer.Ordinal) &&
                submission.ReplyTo.SequenceEqual(replyTo,StringComparer.Ordinal) &&
                string.Equals(submission.TextBody,body,StringComparison.Ordinal) &&
                string.Equals(submission.HtmlBody,html,StringComparison.Ordinal) &&
                CryptographicOperations.FixedTimeEquals(submission.CopyFingerprint(),reader.GetFieldValue<byte[]>(16)))
                lease=new(reference,reader.GetFieldValue<DateTimeOffset>(3),reader.GetInt32(4),fence,submission,name);
        }
        // Corrupt or noncanonical payload is never handed to transport.
        if (lease is null) await CompleteAsync(reference,OutboxCompletion.PermanentFailure,ct);
        return lease;
    }

    public async Task<Guid?> BeginHandoffAsync(OutboxLeaseReference reference,DkimHandoffRevision revision,CancellationToken ct)
    {
        EnsureValidated();
        if (revision is null || revision.TenantId!=reference.TenantId || revision.KeyId==Guid.Empty ||
            revision.DomainVersion<0 || revision.PublicationVersion<0) return null;
        await using var command=source.CreateCommand("SELECT rystem_api_key_outbox_worker_begin(@tenant,@message,@lease,@key,@domain_version,@publication_version)");
        Bind(command,reference);
        command.Parameters.AddWithValue("key",revision.KeyId);
        command.Parameters.AddWithValue("domain_version",revision.DomainVersion);
        command.Parameters.AddWithValue("publication_version",revision.PublicationVersion);
        return await command.ExecuteScalarAsync(ct) is Guid token && token!=Guid.Empty?token:null;
    }

    public async Task<bool> CompleteAsync(OutboxLeaseReference reference,OutboxCompletion completion,CancellationToken ct)
    {
        EnsureValidated();
        if (!Enum.IsDefined(completion)) return false;
        await using var command=source.CreateCommand("SELECT rystem_api_key_outbox_worker_complete(@tenant,@message,@lease,@completion)");
        Bind(command,reference);
        command.Parameters.AddWithValue("completion",(int)completion);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private static void Bind(NpgsqlCommand command,OutboxLeaseReference reference)
    {
        command.Parameters.AddWithValue("tenant",reference.TenantId);
        command.Parameters.AddWithValue("message",reference.MessageId);
        command.Parameters.AddWithValue("lease",reference.LeaseId);
    }

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("Outbox worker database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
