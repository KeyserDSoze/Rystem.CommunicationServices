using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The delivery role: restricted functions and no table privilege. The dispatcher of the web application
/// holds six functions; a delivery host also reserves sending addresses and runs their checks.</summary>
public sealed class PostgresDeliveryStore(NpgsqlDataSource dataSource)
    : IDeliveryStore, IDirectRouteStore, IPreflightStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresDeliveryStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    private static readonly (string Name, int Arguments)[] Dispatcher =
    [
        ("rystem_delivery_claim", 1), ("rystem_delivery_route", 4), ("rystem_delivery_begin", 8),
        ("rystem_delivery_complete", 10), ("rystem_delivery_release", 5), ("rystem_delivery_content", 4),
        ("rystem_delivery_return_path", 4), ("rystem_delivery_unsubscribe", 4), ("rystem_delivery_backlog", 1),
        ("rystem_delivery_sending_announce", 1), ("rystem_delivery_attachments", 4), ("rystem_delivery_scan_record", 6)
    ];
    private static readonly (string Name, int Arguments)[] DeliveryHost =
    [
        .. Dispatcher, ("rystem_delivery_reserve", 6), ("rystem_delivery_finish", 6), ("rystem_delivery_heartbeat", 3),
        ("rystem_delivery_preflight_claim", 2), ("rystem_delivery_preflight_complete", 5),
        ("rystem_delivery_direct_ready", 2)
    ];

    /// <summary>The dispatcher inside the web application, whose other database roles it must differ from.</summary>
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
        await RequireOnlyAsync(connection, Dispatcher, ct);
        validated = true;
    }

    /// <summary>A delivery host holds only this capability and the DKIM signing one, which must be another role.</summary>
    public async Task ValidateHostAsync(NpgsqlDataSource signing, CancellationToken ct = default)
    {
        validated = false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var other = await signing.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
        var keys = await RuntimeDatabaseGuard.IdentityAsync(other, ct);
        if (identity.Role == keys.Role || identity.Database != keys.Database || identity.Schema != keys.Schema)
            throw new InvalidOperationException("Delivery and signing need distinct roles in the same database/schema.");
        await RequireOnlyAsync(connection, DeliveryHost, ct);
        validated = true;
    }

    private static async Task RequireOnlyAsync(NpgsqlConnection connection, (string Name, int Arguments)[] functions,
        CancellationToken ct)
    {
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
                AND (SELECT count(*)=cardinality(@names) AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND p.pronargs=(@arguments)[array_position(@names,p.proname::text)]),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname::text=ANY(@names))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND NOT p.proname::text=ANY(@names)
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """, connection);
        command.Parameters.AddWithValue("names", functions.Select(x => x.Name).ToArray());
        command.Parameters.AddWithValue("arguments", functions.Select(x => x.Arguments).ToArray());
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Delivery role requires only the restricted delivery functions and no table privileges.");
    }

    public Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds, CancellationToken ct) =>
        ClaimAsync(kinds, [], ct);

    public async Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds,
        IReadOnlyCollection<Guid> passedOver, CancellationToken ct)
    {
        EnsureValidated();
        if (await ClaimRowAsync(kinds, passedOver, ct) is not { } row) return null;
        var (reference, fence) = (row.Reference, row.Fence);
        // The options are read apart from the claim, whose columns stay as they are; they are part of the fingerprint.
        // Only mail of an API key can ask for unsubscribe headers, and only a message with address roles can have
        // attachments.
        (UnsubscribeRequest? Request, string? Link) unsubscribe =
            fence.KeyId == Guid.Empty ? default : await UnsubscribeAsync(reference, ct);
        var files = fence.Mailbox || row.ToCount is null ? [] : await AttachmentsAsync(reference, ct);

        var recipients = row.Recipients;
        var toCount = row.ToCount ?? recipients.Length;
        var ccCount = row.CcCount;
        var submission = toCount >= 0 && ccCount >= 0 && toCount <= recipients.Length - ccCount
            ? fence.Mailbox
                ? EmailSubmission.TryCreateStored(fence.SenderId, fence.Address, recipients[..toCount],
                    recipients[toCount..(toCount + ccCount)], recipients[(toCount + ccCount)..], row.IdempotencyKey,
                    row.Fingerprint)
                : EmailSubmission.TryCreate(fence.SenderId, fence.Address, recipients[..toCount], row.Subject, row.Text,
                    row.Html, row.IdempotencyKey, recipients[toCount..(toCount + ccCount)],
                    recipients[(toCount + ccCount)..], row.ReplyTo, unsubscribe.Request)
            : null;
        if (files.Count > 0)
            submission = files.Any(x => x is null) ? null : submission?.WithAttachments(files
                .Select(x => new SubmissionAttachment(x!.UploadId, x.Descriptor.Digest(), x.Descriptor)).ToArray());
        if (unsubscribe.Link is { } link) submission = submission?.WithUnsubscribeLink(link);
        if (submission is not null && string.Equals(submission.From, fence.Address, StringComparison.Ordinal) &&
            string.Equals(row.Name, SenderDisplayName.Normalize(row.Name), StringComparison.Ordinal) &&
            submission.EnvelopeRecipients.SequenceEqual(recipients, StringComparer.Ordinal) &&
            submission.ReplyTo.SequenceEqual(row.ReplyTo, StringComparer.Ordinal) &&
            string.Equals(submission.TextBody, row.Text, StringComparison.Ordinal) &&
            string.Equals(submission.HtmlBody, row.Html, StringComparison.Ordinal) &&
            row.Ordinals.Length > 0 && row.Ordinals.All(x => x >= 1 && x <= recipients.Length) &&
            CryptographicOperations.FixedTimeEquals(submission.CopyFingerprint(), row.Fingerprint))
            return new(reference, row.Kind, row.Attempts, row.Ordinals,
                new(new(reference.TenantId, reference.MessageId, reference.LeaseId), row.LeaseUntil, row.Attempts, fence,
                    submission, row.Name))
            { Attachments = files.Select(x => x!).ToArray() };
        // What cannot be put together as it was accepted is never handed to a transport, and never failed for it: the
        // reason may pass, such as a worker of an older release during an upgrade. The lease runs out, the unit is tried
        // again, and it expires if it never fits.
        throw new InvalidDataException("A claimed delivery could not be put together and is left for lease recovery.");
    }

    private sealed record ClaimedRow(DeliveryReference Reference, DateTimeOffset LeaseUntil, TransportKind Kind, int Attempts,
        int[] Ordinals, ApiKeySendFence Fence, string IdempotencyKey, byte[] Fingerprint, string[] Recipients,
        string? Subject, string? Text, string? Html, int? ToCount, int CcCount, string[] ReplyTo, string? Name);

    /// <summary>The claim, read to its end and closed. PostgreSQL sends a large row before it commits the statement that
    /// made it, so until then no other connection sees the lease, and the claim may still fail.</summary>
    private async Task<ClaimedRow?> ClaimRowAsync(IReadOnlyCollection<TransportKind> kinds,
        IReadOnlyCollection<Guid> passedOver, CancellationToken ct)
    {
        // One batch is one transaction: what the claim is told holds for it alone. This store writes messages with
        // files, so it asks for them.
        await using var command = source.CreateCommand("""
            SELECT set_config('rystem.claim_files', 'true', true), set_config('rystem.claim_skip', @skip, true);
            SELECT * FROM rystem_delivery_claim(@kinds)
            """);
        command.Parameters.AddWithValue("skip", string.Join(',', passedOver));
        command.Parameters.AddWithValue("kinds", NpgsqlDbType.Array | NpgsqlDbType.Integer, kinds.Select(x => (int)x).ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        await ContentSql.PassSettingsAsync(reader, ct);
        if (!await reader.ReadAsync(ct)) return null;
        // Only a portal test and a submitted message have no key, and only the latter has no subject here; the
        // database enforces both.
        var mailbox = reader.IsDBNull(21);
        var reference = new DeliveryReference(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3));
        var fence = new ApiKeySendFence(reference.TenantId, reader.IsDBNull(8) ? Guid.Empty : reader.GetGuid(8),
            reader.GetGuid(9), reader.GetGuid(10), reader.GetString(11), reader.GetString(12), reader.GetInt64(13),
            reader.GetInt64(14), reader.GetInt64(15), reader.IsDBNull(16) ? null : reader.GetGuid(16),
            reader.IsDBNull(17) ? null : reader.GetInt64(17), !mailbox && reader.IsDBNull(8), mailbox);
        return new(reference, reader.GetFieldValue<DateTimeOffset>(4), (TransportKind)reader.GetInt16(5), reader.GetInt32(6),
            reader.GetFieldValue<int[]>(7), fence, reader.GetString(18), reader.GetFieldValue<byte[]>(19),
            reader.GetFieldValue<string[]>(20), mailbox ? null : reader.GetString(21),
            reader.IsDBNull(22) ? null : reader.GetString(22), reader.IsDBNull(23) ? null : reader.GetString(23),
            reader.IsDBNull(24) ? null : reader.GetInt32(24), reader.IsDBNull(25) ? 0 : reader.GetInt32(25),
            reader.IsDBNull(26) ? [] : reader.GetFieldValue<string[]>(26),
            reader.IsDBNull(27) ? null : reader.GetString(27));
    }

    /// <returns>Null in place of an attachment whose record no longer describes content.</returns>
    private async Task<IReadOnlyList<DeliveryAttachment?>> AttachmentsAsync(DeliveryReference reference, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_delivery_attachments(@tenant,@message,@delivery,@lease)");
        Bind(command, reference);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var files = new List<DeliveryAttachment?>();
        while (await reader.ReadAsync(ct))
        {
            var upload = reader.GetGuid(0);
            var descriptor = reader.IsDBNull(1) || reader.IsDBNull(5) ? null : AttachmentDescriptor.TryCreate(
                reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
            files.Add(descriptor is null ? null : new(upload, descriptor, new(new(reference.TenantId, upload),
                descriptor.Length, descriptor.Sha256, reader.GetFieldValue<byte[]>(5)), reader.GetBoolean(6),
                reader.GetBoolean(7)));
        }
        return files;
    }

    public async Task<bool> RecordScanAsync(DeliveryReference reference, Guid uploadId, bool infected, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand(
            "SELECT rystem_delivery_scan_record(@tenant,@message,@delivery,@lease,@upload,@infected)");
        Bind(command, reference);
        command.Parameters.AddWithValue("upload", uploadId);
        command.Parameters.AddWithValue("infected", infected);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private async Task<(UnsubscribeRequest?, string?)> UnsubscribeAsync(DeliveryReference reference, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_delivery_unsubscribe(@tenant,@message,@delivery,@lease)");
        Bind(command, reference);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return default;
        var hosted = reader.GetInt16(0) == (short)UnsubscribeMode.Hosted;
        var url = reader.IsDBNull(1) ? null : reader.GetString(1);
        var request = UnsubscribeRequest.TryCreate(hosted ? "hosted" : "custom", hosted ? null : url,
            reader.IsDBNull(2) ? null : reader.GetString(2));
        return (request, hosted ? url : null);
    }

    /// <returns>Null unless the lease holds a submitted message.</returns>
    public async Task<ContentReference?> ContentAsync(DeliveryReference reference, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT * FROM rystem_delivery_content(@tenant,@message,@delivery,@lease)");
        Bind(command, reference);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(new(reference.TenantId, reader.GetGuid(0)), reader.GetInt64(1), reader.GetString(2), reader.GetFieldValue<byte[]>(3))
            : null;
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

    public async Task<string?> ReturnPathLabelAsync(DeliveryReference reference, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT rystem_delivery_return_path(@tenant,@message,@delivery,@lease)");
        Bind(command, reference);
        return await command.ExecuteScalarAsync(ct) as string;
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

    public async Task<DirectReservation?> ReserveAsync(DeliveryReference reference, DeliveryNode node, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand(
            "SELECT * FROM rystem_delivery_reserve(@tenant,@message,@delivery,@lease,@node,@addresses)");
        Bind(command, reference);
        Bind(command, node);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return reader.GetInt32(0) != 0 ? new(null) : new(new(reader.GetGuid(1), IPAddress.Parse(reader.GetString(2)),
            IPAddress.Parse(reader.GetString(3)), reader.GetString(4), reader.GetString(5),
            reader.GetFieldValue<DateTimeOffset>(6)));
    }

    public async Task<bool> FinishAsync(DeliveryReference reference, TlsLevel? tls, bool throttled, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand(
            "SELECT rystem_delivery_finish(@tenant,@message,@delivery,@lease,@tls,@throttled)");
        Bind(command, reference);
        command.Parameters.AddWithValue("tls", NpgsqlDbType.Text,
            (object?)tls?.ToString().ToLowerInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("throttled", throttled);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    /// <summary>Automatic pauses at least this old that nobody has been told of yet. Each is given to one caller,
    /// once.</summary>
    public async Task<IReadOnlyList<(Guid TenantId, int Answered, int Failures, int Complaints)>> AnnounceSendingPausesAsync(
        TimeSpan olderThan, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT * FROM rystem_delivery_sending_announce($1)");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = (int)olderThan.TotalSeconds });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var paused = new List<(Guid, int, int, int)>();
        while (await reader.ReadAsync(ct))
            paused.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        return paused;
    }

    /// <summary>Units of these kinds that are due now.</summary>
    public async Task<long> BacklogAsync(IReadOnlyCollection<TransportKind> kinds, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT rystem_delivery_backlog(@kinds)");
        command.Parameters.AddWithValue("kinds", NpgsqlDbType.Array | NpgsqlDbType.Integer, kinds.Select(x => (int)x).ToArray());
        return await command.ExecuteScalarAsync(ct) is long count ? count : 0;
    }

    /// <summary>Whether this host takes direct mail now: false while another one can send it and this one cannot.</summary>
    public async Task<bool> DirectReadyAsync(DeliveryNode node, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT rystem_delivery_direct_ready(@node,@addresses)");
        Bind(command, node);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task HeartbeatAsync(DeliveryNode node, IReadOnlyCollection<TransportKind> kinds, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT rystem_delivery_heartbeat(@node,@addresses,@kinds)");
        Bind(command, node);
        command.Parameters.AddWithValue("kinds", NpgsqlDbType.Array | NpgsqlDbType.Integer, kinds.Select(x => (int)x).ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<PreflightAssignment>> ClaimPreflightAsync(DeliveryNode node, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT * FROM rystem_delivery_preflight_claim(@node,@addresses)");
        Bind(command, node);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<PreflightAssignment>();
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), IPAddress.Parse(reader.GetString(3)),
                IPAddress.Parse(reader.GetString(4)), reader.GetString(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9), reader.GetFieldValue<string[]>(10), reader.GetFieldValue<string[]>(11),
                reader.IsDBNull(12) ? null : new(reader.GetGuid(12), reader.GetGuid(13), reader.GetString(14))));
        return result;
    }

    public async Task<bool> CompletePreflightAsync(DeliveryNode node, PreflightAssignment assignment,
        IReadOnlyList<PreflightResult> results, CancellationToken ct)
    {
        EnsureValidated();
        var checks = JsonSerializer.Serialize(results.Select(x => new
        {
            check = (int)x.Check, outcome = x.Outcome.ToString().ToLowerInvariant(), code = x.Code
        }));
        await using var command = source.CreateCommand(
            "SELECT rystem_delivery_preflight_complete(@node,@address,@address_revision,@checks_revision,@checks)");
        command.Parameters.AddWithValue("node", node.Name);
        command.Parameters.AddWithValue("address", assignment.AddressId);
        command.Parameters.AddWithValue("address_revision", assignment.AddressRevision);
        command.Parameters.AddWithValue("checks_revision", assignment.ChecksRevision);
        command.Parameters.AddWithValue("checks", NpgsqlDbType.Jsonb, checks);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private static void Bind(NpgsqlCommand command, DeliveryNode node)
    {
        command.Parameters.AddWithValue("node", node.Name);
        command.Parameters.AddWithValue("addresses", node.LocalAddresses.Select(x => x.ToString()).ToArray());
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
