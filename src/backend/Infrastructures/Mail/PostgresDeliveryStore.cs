using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The delivery role: five restricted functions and no table privilege.</summary>
public sealed class PostgresDeliveryStore(NpgsqlDataSource dataSource) : IDeliveryStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresDeliveryStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct = default)
    {
        validated = false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var auth = await authSource.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
        var admin = await RuntimeDatabaseGuard.IdentityAsync(auth, ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (identity.Role == admin.Role || identity.Role == scoped.Role ||
            identity.Database != admin.Database || identity.Schema != admin.Schema ||
            identity.Database != scoped.Database || identity.Schema != scoped.Schema)
            throw new InvalidOperationException("Delivery requires a distinct role in the same database/schema.");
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
                AND (SELECT count(*)=5 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND ((p.proname='rystem_delivery_claim' AND p.pronargs=1)
                        OR (p.proname='rystem_delivery_route' AND p.pronargs=4)
                        OR (p.proname='rystem_delivery_begin' AND p.pronargs=8)
                        OR (p.proname='rystem_delivery_complete' AND p.pronargs=10)
                        OR (p.proname='rystem_delivery_release' AND p.pronargs=5))),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname IN ('rystem_delivery_claim','rystem_delivery_route',
                        'rystem_delivery_begin','rystem_delivery_complete','rystem_delivery_release'))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname NOT IN ('rystem_delivery_claim','rystem_delivery_route',
                        'rystem_delivery_begin','rystem_delivery_complete','rystem_delivery_release')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Delivery role requires only the restricted delivery functions and no table privileges.");
        validated = true;
    }

    public async Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds, CancellationToken ct)
    {
        EnsureValidated();
        DeliveryReference reference;
        DeliveryLease? lease = null;
        int[] ordinals;
        await using (var command = source.CreateCommand("SELECT * FROM rystem_delivery_claim(@kinds)"))
        {
            command.Parameters.AddWithValue("kinds", NpgsqlDbType.Array | NpgsqlDbType.Integer, kinds.Select(x => (int)x).ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            reference = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3));
            ordinals = reader.GetFieldValue<int[]>(7);
            // Only a portal test has no key; the database enforces it.
            var portalTest = reader.IsDBNull(8);
            var fence = new ApiKeySendFence(reference.TenantId, portalTest ? Guid.Empty : reader.GetGuid(8), reader.GetGuid(9),
                reader.GetGuid(10), reader.GetString(11), reader.GetString(12), reader.GetInt64(13), reader.GetInt64(14),
                reader.GetInt64(15), reader.IsDBNull(16) ? null : reader.GetGuid(16),
                reader.IsDBNull(17) ? null : reader.GetInt64(17), portalTest);
            var recipients = reader.GetFieldValue<string[]>(20);
            var subject = reader.GetString(21);
            var body = reader.IsDBNull(22) ? null : reader.GetString(22);
            var html = reader.IsDBNull(23) ? null : reader.GetString(23);
            var toCount = reader.IsDBNull(24) ? recipients.Length : reader.GetInt32(24);
            var ccCount = reader.IsDBNull(25) ? 0 : reader.GetInt32(25);
            var replyTo = reader.IsDBNull(26) ? [] : reader.GetFieldValue<string[]>(26);
            var name = reader.IsDBNull(27) ? null : reader.GetString(27);
            var submission = toCount >= 0 && ccCount >= 0 && toCount <= recipients.Length - ccCount
                ? EmailSubmission.TryCreate(fence.SenderId, fence.Address, recipients[..toCount], subject, body, html,
                    reader.GetString(18), recipients[toCount..(toCount + ccCount)], recipients[(toCount + ccCount)..], replyTo)
                : null;
            if (submission is not null && string.Equals(submission.From, fence.Address, StringComparison.Ordinal) &&
                string.Equals(name, SenderDisplayName.Normalize(name), StringComparison.Ordinal) &&
                submission.EnvelopeRecipients.SequenceEqual(recipients, StringComparer.Ordinal) &&
                submission.ReplyTo.SequenceEqual(replyTo, StringComparer.Ordinal) &&
                string.Equals(submission.TextBody, body, StringComparison.Ordinal) &&
                string.Equals(submission.HtmlBody, html, StringComparison.Ordinal) &&
                ordinals.Length > 0 && ordinals.All(x => x >= 1 && x <= recipients.Length) &&
                CryptographicOperations.FixedTimeEquals(submission.CopyFingerprint(), reader.GetFieldValue<byte[]>(19)))
                lease = new(reference, (TransportKind)reader.GetInt16(5), reader.GetInt32(6), ordinals,
                    new(new(reference.TenantId, reference.MessageId, reference.LeaseId),
                        reader.GetFieldValue<DateTimeOffset>(4), reader.GetInt32(6), fence, submission, name));
        }
        // Corrupt or noncanonical payload is never handed to a transport.
        if (lease is null)
            await CompleteAsync(reference, ordinals.Select(x => new RecipientResult(x, RecipientState.Failed)).ToArray(),
                "permanent_failure", TimeSpan.Zero, ct);
        return lease;
    }

    public async Task<DeliveryRoute?> RouteAsync(DeliveryReference reference, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT * FROM rystem_delivery_route(@tenant,@message,@delivery,@lease)");
        Bind(command, reference);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var status = reader.GetInt32(0) switch
        {
            0 => TransportSelectionStatus.Selected,
            1 => TransportSelectionStatus.NotConfigured,
            2 => TransportSelectionStatus.NotAllowed,
            _ => TransportSelectionStatus.Unavailable
        };
        var relay = reader.IsDBNull(1) ? null : new StoredRelaySecret(
            new(reader.GetString(1), reader.GetInt32(2), (RelayTlsMode)reader.GetInt16(3), reader.GetString(4)),
            new(reader.GetString(6), reader.GetFieldValue<byte[]>(5)), reader.GetInt64(7));
        return new(status, reader.GetInt64(8), relay);
    }

    public async Task<BegunHandoff?> BeginAsync(DeliveryReference reference, DkimHandoffRevision revision, long routeRevision,
        CancellationToken ct)
    {
        EnsureValidated();
        if (revision is null || revision.TenantId != reference.TenantId || revision.KeyId == Guid.Empty ||
            revision.DomainVersion < 0 || revision.PublicationVersion < 0) return null;
        await using var command = source.CreateCommand(
            "SELECT * FROM rystem_delivery_begin(@tenant,@message,@delivery,@lease,@key,@domain_version,@publication_version,@revision)");
        Bind(command, reference);
        command.Parameters.AddWithValue("key", revision.KeyId);
        command.Parameters.AddWithValue("domain_version", revision.DomainVersion);
        command.Parameters.AddWithValue("publication_version", revision.PublicationVersion);
        command.Parameters.AddWithValue("revision", routeRevision);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetFieldValue<int[]>(1)) : null;
    }

    public async Task<bool> CompleteAsync(DeliveryReference reference, IReadOnlyList<RecipientResult> recipients, string? reason,
        TimeSpan retryAfter, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand(
            "SELECT rystem_delivery_complete(@tenant,@message,@delivery,@lease,@ordinals,@states,@codes,@enhanced,@reason,@retry)");
        Bind(command, reference);
        command.Parameters.AddWithValue("ordinals", NpgsqlDbType.Array | NpgsqlDbType.Integer, recipients.Select(x => x.Ordinal).ToArray());
        command.Parameters.AddWithValue("states", NpgsqlDbType.Array | NpgsqlDbType.Integer, recipients.Select(x => (int)x.State).ToArray());
        command.Parameters.AddWithValue("codes", NpgsqlDbType.Array | NpgsqlDbType.Integer, recipients.Select(x => x.Code).ToArray());
        command.Parameters.AddWithValue("enhanced", NpgsqlDbType.Array | NpgsqlDbType.Text, recipients.Select(x => x.EnhancedStatus).ToArray());
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("retry", retryAfter.TotalSeconds);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<bool> ReleaseAsync(DeliveryReference reference, TimeSpan delay, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT rystem_delivery_release(@tenant,@message,@delivery,@lease,@delay)");
        Bind(command, reference);
        command.Parameters.AddWithValue("delay", delay.TotalSeconds);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private static void Bind(NpgsqlCommand command, DeliveryReference reference)
    {
        command.Parameters.AddWithValue("tenant", reference.TenantId);
        command.Parameters.AddWithValue("message", reference.MessageId);
        command.Parameters.AddWithValue("delivery", reference.DeliveryId);
        command.Parameters.AddWithValue("lease", reference.LeaseId);
    }

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("Delivery database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
