using Npgsql;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Business.Mail;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed partial class PostgresEmailOutboxStore(NpgsqlDataSource dataSource, bool templates = false)
    : IEmailOutboxStore, IHostedUnsubscribeLinks, IUnsubscribeStore, IAsyncDisposable
{
    /// <summary>Raised by the database when the organization's subscription does not allow sending (013).</summary>
    public const string SubscriptionInactive = "RY403";
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    // With templates enabled the same login also holds the three template functions, and never otherwise.
    private readonly string[] functions = templates
        ? ["rystem_api_key_outbox_enqueue", "rystem_api_key_unsubscribe_base", "rystem_api_key_unsubscribe",
            "rystem_api_key_outbox_replay", "rystem_api_key_content_refused", "rystem_api_key_content_precheck", "rystem_api_key_upload_resolve",
            "rystem_api_key_outbox_template_replay", "rystem_api_key_outbox_template_read", "rystem_api_key_outbox_template_enqueue"]
        : ["rystem_api_key_outbox_enqueue", "rystem_api_key_unsubscribe_base", "rystem_api_key_unsubscribe",
            "rystem_api_key_outbox_replay", "rystem_api_key_content_refused", "rystem_api_key_content_precheck",
            "rystem_api_key_upload_resolve"];

    public PostgresEmailOutboxStore(string connectionString, bool templates = false)
        : this(NpgsqlDataSource.Create(connectionString), templates) { }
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
                AND (SELECT count(*)=cardinality(@functions) AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND p.pronargs=CASE p.proname WHEN 'rystem_api_key_outbox_enqueue' THEN 25
                        WHEN 'rystem_api_key_outbox_template_enqueue' THEN 28 WHEN 'rystem_api_key_unsubscribe_base' THEN 0
                        WHEN 'rystem_api_key_unsubscribe' THEN 1 WHEN 'rystem_api_key_outbox_replay' THEN 14
                        WHEN 'rystem_api_key_content_refused' THEN 2
                        WHEN 'rystem_api_key_content_precheck' THEN 4 WHEN 'rystem_api_key_upload_resolve' THEN 4
                        ELSE 13 END),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname=ANY(@functions))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname<>ALL(@functions)
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        command.Parameters.AddWithValue("functions",functions);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Outbox enqueue role requires only the restricted outbox enqueue functions of the template setting and no table privileges.");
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
                @to_count,@cc_count,@reply_to,@unsubscribe_mode,@unsubscribe_url,@unsubscribe_mailto,@unsubscribe_hash)
            """);
        Bind(command,fence,submission);
        NpgsqlDataReader opened;
        try { opened = await ContentSql.ExecuteAsync(command,submission,ct); }
        catch (PostgresException ex) when (ex.SqlState == ContentSql.SenderRenamed) { return new(OutboxEnqueueStatus.ContentUnchecked); }
        catch (PostgresException ex) when (AttachmentRefusal(ex) is { } unfit) { return new(unfit); }
        catch (PostgresException ex) when (ex.SqlState == SubscriptionInactive) { return new(OutboxEnqueueStatus.SubscriptionInactive); }
        catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived) { return new(OutboxEnqueueStatus.ServiceArchived); }
        catch (PostgresException ex) when (SendingSql.Refusal(ex) is { } refusal)
        { return new(OutboxEnqueueStatus.SendingRefused, Refusal: refusal); }
        await using var reader = opened;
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
            10 => new(OutboxEnqueueStatus.SenderDomainNotReady),
            11 => new(OutboxEnqueueStatus.RecipientUnsubscribed),
            12 => new(OutboxEnqueueStatus.UnsubscribeUnavailable),
            _ => new(OutboxEnqueueStatus.Denied)
        };
    }

    /// <summary>Raised by the database when the uploads of a new message may not be sent (001).</summary>
    private static OutboxEnqueueStatus? AttachmentRefusal(PostgresException error) => error.SqlState switch
    {
        "RY440" => OutboxEnqueueStatus.UploadUnavailable,
        "RY441" => OutboxEnqueueStatus.AttachmentsDisabled,
        "RY442" => OutboxEnqueueStatus.AttachmentLimitExceeded,
        "RY443" => OutboxEnqueueStatus.AttachmentScanRequired,
        _ => null
    };

    public async Task<IReadOnlyList<SubmissionAttachment>?> ResolveUploadsAsync(ApiKeySendFence fence,
        IReadOnlyList<Guid> uploads,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        await using var command = source.CreateCommand("SELECT * FROM rystem_api_key_upload_resolve(@tenant,@key,@sender,@uploads)");
        command.Parameters.AddWithValue("tenant",fence.TenantId);
        command.Parameters.AddWithValue("key",fence.KeyId);
        command.Parameters.AddWithValue("sender",fence.SenderId);
        command.Parameters.AddWithValue("uploads",NpgsqlDbType.Array | NpgsqlDbType.Uuid,uploads.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        var found = new List<SubmissionAttachment>(uploads.Count);
        while (await reader.ReadAsync(ct))
            found.Add(new(reader.GetGuid(0),reader.GetFieldValue<byte[]>(1),reader.IsDBNull(2) ? null
                : AttachmentDescriptor.TryCreate(reader.GetString(2),reader.GetString(3),reader.GetInt64(4),reader.GetString(5))));
        return found.Select(x => x.UploadId).SequenceEqual(uploads) ? found : null;
    }

    public async Task<OutboxEnqueueResult?> ReplayAsync(ApiKeySendFence fence,EmailSubmission submission,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        await using var command = source.CreateCommand("""
            SELECT * FROM rystem_api_key_outbox_replay(@tenant,@key,@sender,@domain,@address,@name,@tv,@sv,@dv,@group,@gv,
                @idempotency,@fingerprint,@fingerprint_version)
            """);
        BindFence(command,fence);
        command.Parameters.AddWithValue("idempotency",submission.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
        command.Parameters.AddWithValue("fingerprint_version",submission.FingerprintVersionNumber);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(OutboxEnqueueStatus.Denied);
        return reader.GetInt32(0) switch
        {
            9 => null,
            2 when !reader.IsDBNull(1) => new(OutboxEnqueueStatus.Duplicate,reader.GetGuid(1)),
            3 => new(OutboxEnqueueStatus.Conflict),
            _ => new(OutboxEnqueueStatus.Denied)
        };
    }

    public async Task<SendingPrecheck?> PrecheckAsync(ApiKeySendFence fence,int recipients,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        await using var command = source.CreateCommand(
            "SELECT * FROM rystem_api_key_content_precheck(@tenant,@key,@sender,@recipients)");
        command.Parameters.AddWithValue("tenant",fence.TenantId);
        command.Parameters.AddWithValue("key",fence.KeyId);
        command.Parameters.AddWithValue("sender",fence.SenderId);
        command.Parameters.AddWithValue("recipients",recipients);
        return await ContentSql.PrecheckAsync(command,ct);
    }

    public async Task ContentRefusedAsync(ApiKeySendFence fence,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        await using var command = source.CreateCommand("SELECT rystem_api_key_content_refused(@tenant,@key)");
        command.Parameters.AddWithValue("tenant",fence.TenantId);
        command.Parameters.AddWithValue("key",fence.KeyId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void BindFence(NpgsqlCommand command,ApiKeySendFence fence)
    {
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
    }

    private static void Bind(NpgsqlCommand command,ApiKeySendFence fence,EmailSubmission submission)
    {
        BindFence(command,fence);
        command.Parameters.AddWithValue("idempotency",submission.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
        command.Parameters.AddWithValue("recipients",NpgsqlDbType.Array | NpgsqlDbType.Text,submission.EnvelopeRecipients.ToArray());
        command.Parameters.AddWithValue("subject",submission.Subject);
        command.Parameters.AddWithValue("body",NpgsqlDbType.Text,(object?)submission.TextBody ?? DBNull.Value);
        command.Parameters.AddWithValue("html",NpgsqlDbType.Text,(object?)submission.HtmlBody ?? DBNull.Value);
        command.Parameters.AddWithValue("fingerprint_version",submission.FingerprintVersionNumber);
        // Address roles are stored only for v3; null means that every recipient is To.
        var addressed=submission.FingerprintVersionNumber is 3 or 5;
        command.Parameters.AddWithValue("to_count",NpgsqlDbType.Integer,addressed?submission.Recipients.Count:DBNull.Value);
        command.Parameters.AddWithValue("cc_count",NpgsqlDbType.Integer,addressed?submission.Cc.Count:DBNull.Value);
        command.Parameters.AddWithValue("reply_to",NpgsqlDbType.Array | NpgsqlDbType.Text,
            submission.ReplyTo.Count>0?submission.ReplyTo.ToArray():DBNull.Value);
        BindUnsubscribe(command,submission);
    }

    private static void BindUnsubscribe(NpgsqlCommand command,EmailSubmission submission)
    {
        var option=submission.Unsubscribe;
        command.Parameters.AddWithValue("unsubscribe_mode",NpgsqlDbType.Smallint,
            option is null?DBNull.Value:(object)(short)option.Mode);
        command.Parameters.AddWithValue("unsubscribe_url",NpgsqlDbType.Text,(object?)submission.UnsubscribeUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("unsubscribe_mailto",NpgsqlDbType.Text,(object?)option?.Mailto ?? DBNull.Value);
        // Only the hash of the hosted token is kept for the click.
        var link=option?.Mode==UnsubscribeMode.Hosted?submission.UnsubscribeUrl:null;
        command.Parameters.AddWithValue("unsubscribe_hash",NpgsqlDbType.Bytea,
            link is null?DBNull.Value:(object)UnsubscribeService.Hash(link[(link.LastIndexOf('/')+1)..]));
    }

    public async Task<string?> CreateAsync(CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        await using var command = source.CreateCommand("SELECT rystem_api_key_unsubscribe_base()");
        return await command.ExecuteScalarAsync(ct) is string address
            ? address + UnsubscribeService.Route + UnsubscribeService.NewToken() : null;
    }

    public async Task ConfirmAsync(byte[] tokenHash,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Outbox enqueue database role has not been validated.");
        await using var command = source.CreateCommand("SELECT rystem_api_key_unsubscribe(@hash)");
        command.Parameters.AddWithValue("hash",tokenHash);
        await command.ExecuteNonQueryAsync(ct);
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
