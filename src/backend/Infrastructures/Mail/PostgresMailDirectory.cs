using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The mail directory on the tenant role (008): every change locks the organization and the acting
/// administrator, is audited, and can read no message content. The one thing it writes into a mailbox is the notice
/// to a user about their app passwords (OQ-031).</summary>
public sealed partial class PostgresMailDirectory(TenantDatabase database, IContentStore? content = null,
    ILogger<PostgresMailDirectory>? logger = null) : IMailDirectory
{
    private const int MaximumMailboxes = 10_000, MaximumAliases = 10_000, MaximumPrincipals = 10_000;
    private const int MaximumTargets = 100, MaximumGrants = 100, MaximumSenderRules = 100, MaximumAppPasswords = 20;
    private const long MebiByte = 1024 * 1024, MaximumQuotaBytes = MebiByte * MebiByte;
    private const string MailboxColumns = """
        m.id, m.kind, a.address, m.display_name, m.owner_principal_id, m.enabled, m.hold, m.used_bytes, m.quota_bytes,
        m.message_count, m.quota_messages, m.retention_days, m.service_id
        """;
    private static readonly string[] SpecialFolders = ["", "inbox", "drafts", "sent", "trash", "junk", "archive"];

    public Task<(MailOutcome Outcome, IReadOnlyList<MailDomainView> Domains)> ListDomainsAsync(MembershipActor actor, CancellationToken ct,
        Guid? serviceId = null) =>
        ListAsync(actor, """
            SELECT d.id, d.name, COALESCE(d.verified_until > statement_timestamp(), false) AND d.enabled,
                COALESCE(i.state, 0), i.postmaster_mailbox_id, i.catch_all_mailbox_id, i.mx_checked_at, d.service_id
            FROM email_domains d LEFT JOIN mail_inbound_domains i ON i.tenant_id = d.tenant_id AND i.domain_id = d.id
            WHERE d.tenant_id = @tenant AND d.claimed AND NOT d.retired AND (@service IS NULL OR d.service_id = @service)
            ORDER BY d.name
            """, reader => new MailDomainView(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2),
            (InboundState)reader.GetInt32(3), Id(reader, 4), Id(reader, 5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6), reader.GetGuid(7)), ct,
            ("service", Nullable(NpgsqlDbType.Uuid, serviceId)));

    public Task<MailOutcome> EnableDomainAsync(MembershipActor actor, Guid domainId, Guid postmasterMailboxId, CancellationToken ct) =>
        ChangeAsync(actor, "domain.receiving_enabled", domainId, async scope =>
        {
            var domain = await DomainAsync(scope, actor, domainId, ct);
            if (domain is null) return MailOutcome.NotFound;
            if (!domain.Value.Claimed || !domain.Value.Verified) return MailOutcome.DomainUnavailable;
            if (!await UsableMailboxAsync(scope, actor, postmasterMailboxId, domain.Value.Service, ct)) return MailOutcome.NotFound;
            await ExecuteAsync(scope, """
                INSERT INTO mail_inbound_domains(tenant_id, domain_id, name, state, postmaster_mailbox_id)
                    VALUES (@tenant, @domain, @name, 1, @postmaster)
                ON CONFLICT (tenant_id, domain_id) DO UPDATE SET
                    state = GREATEST(mail_inbound_domains.state, 1), postmaster_mailbox_id = excluded.postmaster_mailbox_id,
                    version = mail_inbound_domains.version + 1
                """, ct, ("tenant", actor.TenantId), ("domain", domainId), ("name", domain.Value.Name), ("postmaster", postmasterMailboxId));
            return MailOutcome.Success;
        }, ct);

    public Task<MailOutcome> RecordMxCheckAsync(MembershipActor actor, Guid domainId, bool points, CancellationToken ct) =>
        ChangeAsync(actor, points ? "domain.receiving_verified" : "domain.receiving_checked", domainId, async scope =>
        {
            // A later check that fails changes nothing: refusing mail an active domain still receives would lose it.
            var changed = await ExecuteAsync(scope, """
                UPDATE mail_inbound_domains SET state = CASE WHEN @points THEN 2 ELSE state END,
                    mx_checked_at = clock_timestamp(), version = version + 1
                WHERE tenant_id = @tenant AND domain_id = @domain AND state > 0
                """, ct, ("tenant", actor.TenantId), ("domain", domainId), ("points", points));
            return changed == 1 ? MailOutcome.Success : MailOutcome.Invalid;
        }, ct);

    public Task<MailOutcome> DisableDomainAsync(MembershipActor actor, Guid domainId, CancellationToken ct) =>
        ChangeAsync(actor, "domain.receiving_disabled", domainId, async scope =>
        {
            var changed = await ExecuteAsync(scope,
                "UPDATE mail_inbound_domains SET state = 0, version = version + 1 WHERE tenant_id = @tenant AND domain_id = @domain",
                ct, ("tenant", actor.TenantId), ("domain", domainId));
            return changed == 1 ? MailOutcome.Success : MailOutcome.NotFound;
        }, ct);

    public Task<MailOutcome> SetCatchAllAsync(MembershipActor actor, Guid domainId, Guid? mailboxId, CancellationToken ct) =>
        ChangeAsync(actor, mailboxId is null ? "domain.catch_all_removed" : "domain.catch_all_set", domainId, async scope =>
        {
            if (mailboxId is { } id && (await DomainAsync(scope, actor, domainId, ct) is not { } domain
                    || !await UsableMailboxAsync(scope, actor, id, domain.Service, ct))) return MailOutcome.NotFound;
            var changed = await ExecuteAsync(scope, """
                UPDATE mail_inbound_domains SET catch_all_mailbox_id = @mailbox, version = version + 1
                WHERE tenant_id = @tenant AND domain_id = @domain
                """, ct, ("tenant", actor.TenantId), ("domain", domainId), ("mailbox", (object?)mailboxId ?? DBNull.Value));
            return changed == 1 ? MailOutcome.Success : MailOutcome.NotFound;
        }, ct);

    public Task<(MailOutcome Outcome, IReadOnlyList<MailboxView> Mailboxes)> ListMailboxesAsync(MembershipActor actor, CancellationToken ct,
        Guid? serviceId = null) =>
        ListAsync(actor, $"""
            SELECT {MailboxColumns} FROM mail_mailboxes m
            JOIN mail_addresses a ON a.tenant_id = m.tenant_id AND a.mailbox_id = m.id
            WHERE m.tenant_id = @tenant AND m.deleted_at IS NULL AND (@service IS NULL OR m.service_id = @service)
            ORDER BY a.address LIMIT {MaximumMailboxes}
            """, Mailbox, ct, ("service", Nullable(NpgsqlDbType.Uuid, serviceId)));

    public async Task<(MailOutcome Outcome, MailboxDetail? Detail)> ReadMailboxAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (MailOutcome.Forbidden, null);
        var mailbox = (await QueryAsync(scope, $"""
            SELECT {MailboxColumns} FROM mail_mailboxes m
            JOIN mail_addresses a ON a.tenant_id = m.tenant_id AND a.mailbox_id = m.id
            WHERE m.tenant_id = @tenant AND m.id = @id AND m.deleted_at IS NULL
            """, Mailbox, ct, ("tenant", actor.TenantId), ("id", id))).FirstOrDefault();
        if (mailbox is null) return (MailOutcome.NotFound, null);
        var grants = await QueryAsync(scope, """
            SELECT principal_id, rights FROM mail_grants WHERE tenant_id = @tenant AND mailbox_id = @id ORDER BY principal_id
            """, reader => new MailGrantView(reader.GetGuid(0), (reader.GetInt16(1) & 1) != 0,
            (reader.GetInt16(1) & 2) != 0, (reader.GetInt16(1) & 4) != 0), ct, ("tenant", actor.TenantId), ("id", id));
        var json = (await QueryAsync(scope, "SELECT rystem_mail_admin_mailbox(@tenant, @id)::text",
            reader => reader.GetString(0), ct, ("tenant", actor.TenantId), ("id", id))).Single();
        using var counted = JsonDocument.Parse(json);
        var folders = counted.RootElement.GetProperty("folders").EnumerateArray().Select(x => new FolderCount(
            SpecialFolders[x.GetProperty("special").GetInt32()], x.GetProperty("messages").GetInt64(),
            x.GetProperty("unread").GetInt64())).ToArray();
        var recent = counted.RootElement.GetProperty("recent").EnumerateArray().Select(x => new ReceivedEntry(
            x.GetProperty("receivedAt").GetDateTimeOffset(), x.GetProperty("size").GetInt64(), x.GetProperty("junk").GetBoolean(),
            x.GetProperty("spf").GetString()!, x.GetProperty("dkim").GetString()!, x.GetProperty("dmarc").GetString()!,
            x.GetProperty("scanned").GetBoolean())).ToArray();
        return (MailOutcome.Success, new(mailbox, grants, folders, recent));
    }

    public async Task<(MailOutcome Outcome, Guid Id)> CreateMailboxAsync(MembershipActor actor, NewMailbox mailbox, CancellationToken ct)
    {
        var name = DisplayName(mailbox.DisplayName);
        if (name is null || !Enum.IsDefined(mailbox.Kind) ||
            (mailbox.Kind == MailboxKind.User) != (mailbox.OwnerPrincipalId is not null) ||
            mailbox.QuotaBytes is < MebiByte or > MaximumQuotaBytes) return (MailOutcome.Invalid, default);
        var id = Guid.NewGuid();
        var outcome = await ChangeAsync(actor, "mailbox.created", id, async scope =>
        {
            var (checkedAddress, address, service) = await ClaimAddressAsync(scope, actor, mailbox.DomainId, mailbox.LocalPart,
                mailbox.ReuseDeletedAddress, ct);
            if (checkedAddress != MailOutcome.Success) return checkedAddress;
            if (mailbox.OwnerPrincipalId is { } owner && !await ExistsAsync(scope,
                    "SELECT 1 FROM mail_principals WHERE tenant_id = @tenant AND id = @id", ct, ("tenant", actor.TenantId), ("id", owner)))
                return MailOutcome.NotFound;
            if (await CountAsync(scope, "SELECT count(*) FROM mail_mailboxes WHERE tenant_id = @tenant AND deleted_at IS NULL", actor, ct)
                >= MaximumMailboxes) return MailOutcome.LimitReached;
            await ExecuteAsync(scope, """
                INSERT INTO mail_mailboxes(tenant_id, id, kind, display_name, owner_principal_id, quota_bytes, quota_messages,
                    service_id)
                SELECT @tenant, @id, @kind, @name, @owner,
                    COALESCE(@quota, s.default_quota_bytes, 10737418240), COALESCE(s.default_quota_messages, 1000000), @service
                FROM (VALUES (1)) one LEFT JOIN mail_settings s ON s.tenant_id = @tenant
                """, ct, ("tenant", actor.TenantId), ("id", id), ("kind", (int)mailbox.Kind), ("name", name),
                ("owner", Nullable(NpgsqlDbType.Uuid, mailbox.OwnerPrincipalId)), ("quota", Nullable(NpgsqlDbType.Bigint, mailbox.QuotaBytes)),
                ("service", service));
            await ExecuteAsync(scope,
                "INSERT INTO mail_addresses(address, tenant_id, domain_id, mailbox_id) VALUES (@address, @tenant, @domain, @id)",
                ct, ("address", address), ("tenant", actor.TenantId), ("domain", mailbox.DomainId), ("id", id));
            return MailOutcome.Success;
        }, ct);
        return (outcome, id);
    }

    public Task<MailOutcome> UpdateMailboxAsync(MembershipActor actor, Guid id, MailboxChanges changes, CancellationToken ct)
    {
        var name = DisplayName(changes.DisplayName);
        if (name is null || changes.QuotaBytes is < MebiByte or > MaximumQuotaBytes ||
            changes.QuotaMessages is < 1 or > 10_000_000 || changes.RetentionDays is < 30 or > 36_500)
            return Task.FromResult(MailOutcome.Invalid);
        return ChangeAsync(actor, "mailbox.changed", id, async scope =>
        {
            var kinds = await QueryAsync(scope, """
                SELECT kind, owner_principal_id FROM mail_mailboxes WHERE tenant_id = @tenant AND id = @id AND deleted_at IS NULL
                """, reader => (Kind: (MailboxKind)reader.GetInt16(0), Owner: Id(reader, 1)), ct, ("tenant", actor.TenantId), ("id", id));
            if (kinds.Count == 0) return MailOutcome.NotFound;
            var owner = changes.OwnerPrincipalId ?? kinds[0].Owner;
            if (kinds[0].Kind == MailboxKind.Shared && changes.OwnerPrincipalId is not null) return MailOutcome.Invalid;
            if (owner is { } principal && !await ExistsAsync(scope,
                    "SELECT 1 FROM mail_principals WHERE tenant_id = @tenant AND id = @id", ct, ("tenant", actor.TenantId), ("id", principal)))
                return MailOutcome.NotFound;
            await ExecuteAsync(scope, """
                UPDATE mail_mailboxes SET display_name = @name, enabled = @enabled, hold = @hold, quota_bytes = @bytes,
                    quota_messages = @messages, retention_days = @retention, owner_principal_id = @owner
                WHERE tenant_id = @tenant AND id = @id
                """, ct, ("tenant", actor.TenantId), ("id", id), ("name", name), ("enabled", changes.Enabled), ("hold", changes.Hold),
                ("bytes", changes.QuotaBytes), ("messages", changes.QuotaMessages),
                ("retention", Nullable(NpgsqlDbType.Integer, changes.RetentionDays)), ("owner", Nullable(NpgsqlDbType.Uuid, owner)));
            return MailOutcome.Success;
        }, ct);
    }

    public Task<MailOutcome> DeleteMailboxAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        ChangeAsync(actor, "mailbox.deleted", id, async scope =>
        {
            var held = await QueryAsync(scope,
                "SELECT hold FROM mail_mailboxes WHERE tenant_id = @tenant AND id = @id AND deleted_at IS NULL",
                reader => reader.GetBoolean(0), ct, ("tenant", actor.TenantId), ("id", id));
            if (held.Count == 0) return MailOutcome.NotFound;
            if (held[0]) return MailOutcome.Held;
            (string, object)[] ids = [("tenant", actor.TenantId), ("id", id)];
            if (await ExistsAsync(scope, """
                    SELECT 1 FROM mail_inbound_domains WHERE tenant_id = @tenant AND state > 0
                        AND (postmaster_mailbox_id = @id OR catch_all_mailbox_id = @id)
                    """, ct, ids)) return MailOutcome.MailboxInUse;
            await ExecuteAsync(scope, """
                UPDATE mail_inbound_domains SET postmaster_mailbox_id = CASE WHEN postmaster_mailbox_id = @id THEN NULL ELSE postmaster_mailbox_id END,
                    catch_all_mailbox_id = CASE WHEN catch_all_mailbox_id = @id THEN NULL ELSE catch_all_mailbox_id END
                WHERE tenant_id = @tenant AND (postmaster_mailbox_id = @id OR catch_all_mailbox_id = @id)
                """, ct, ids);
            await ExecuteAsync(scope, """
                UPDATE mail_addresses SET mailbox_id = NULL, previous_mailbox_id = @id, released_at = clock_timestamp()
                WHERE tenant_id = @tenant AND mailbox_id = @id
                """, ct, ids);
            await ExecuteAsync(scope, "DELETE FROM mail_alias_targets WHERE tenant_id = @tenant AND mailbox_id = @id", ct, ids);
            await ExecuteAsync(scope, "DELETE FROM mail_grants WHERE tenant_id = @tenant AND mailbox_id = @id", ct, ids);
            await ExecuteAsync(scope,
                "UPDATE mail_mailboxes SET enabled = false, deleted_at = clock_timestamp() WHERE tenant_id = @tenant AND id = @id", ct, ids);
            return MailOutcome.Success;
        }, ct);

    public Task<MailOutcome> SetGrantAsync(MembershipActor actor, Guid mailboxId, Guid principalId, MailRights rights, CancellationToken ct) =>
        ChangeAsync(actor, rights == MailRights.None ? "access.removed" : "access.granted", mailboxId, async scope =>
        {
            if ((rights & ~(MailRights.Read | MailRights.Write | MailRights.SendAs)) != 0) return MailOutcome.Invalid;
            if (rights.HasFlag(MailRights.Write)) rights |= MailRights.Read;
            if (!await UsableMailboxAsync(scope, actor, mailboxId, null, ct) || !await ExistsAsync(scope,
                    "SELECT 1 FROM mail_principals WHERE tenant_id = @tenant AND id = @id", ct, ("tenant", actor.TenantId), ("id", principalId)))
                return MailOutcome.NotFound;
            await ExecuteAsync(scope,
                "DELETE FROM mail_grants WHERE tenant_id = @tenant AND mailbox_id = @mailbox AND principal_id = @principal",
                ct, ("tenant", actor.TenantId), ("mailbox", mailboxId), ("principal", principalId));
            if (rights == MailRights.None) return MailOutcome.Success;
            if (await QueryAsync(scope, "SELECT count(*) FROM mail_grants WHERE tenant_id = @tenant AND mailbox_id = @mailbox",
                    reader => reader.GetInt64(0), ct, ("tenant", actor.TenantId), ("mailbox", mailboxId)) is [>= MaximumGrants])
                return MailOutcome.LimitReached;
            await ExecuteAsync(scope,
                "INSERT INTO mail_grants(tenant_id, mailbox_id, principal_id, rights) VALUES (@tenant, @mailbox, @principal, @rights)",
                ct, ("tenant", actor.TenantId), ("mailbox", mailboxId), ("principal", principalId), ("rights", (short)rights));
            return MailOutcome.Success;
        }, ct);

    public Task<(MailOutcome Outcome, IReadOnlyList<MailAliasView> Aliases)> ListAliasesAsync(MembershipActor actor, CancellationToken ct,
        Guid? serviceId = null) =>
        ListAsync(actor, $"""
            SELECT l.id, a.address, l.enabled,
                ARRAY(SELECT t.mailbox_id FROM mail_alias_targets t WHERE t.tenant_id = l.tenant_id AND t.alias_id = l.id ORDER BY 1),
                l.service_id
            FROM mail_aliases l JOIN mail_addresses a ON a.tenant_id = l.tenant_id AND a.alias_id = l.id
            WHERE l.tenant_id = @tenant AND (@service IS NULL OR l.service_id = @service)
            ORDER BY a.address LIMIT {MaximumAliases}
            """, reader => new MailAliasView(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2),
            reader.GetFieldValue<Guid[]>(3), reader.GetGuid(4)), ct, ("service", Nullable(NpgsqlDbType.Uuid, serviceId)));

    public async Task<(MailOutcome Outcome, Guid Id)> CreateAliasAsync(MembershipActor actor, NewAlias alias, CancellationToken ct)
    {
        var targets = alias.MailboxIds?.Distinct().ToArray() ?? [];
        if (targets.Length is < 1 or > MaximumTargets) return (MailOutcome.Invalid, default);
        var id = Guid.NewGuid();
        var outcome = await ChangeAsync(actor, "alias.created", id, async scope =>
        {
            var (checkedAddress, address, service) = await ClaimAddressAsync(scope, actor, alias.DomainId, alias.LocalPart,
                alias.ReuseDeletedAddress, ct);
            if (checkedAddress != MailOutcome.Success) return checkedAddress;
            if (await CountAsync(scope, "SELECT count(*) FROM mail_aliases WHERE tenant_id = @tenant", actor, ct) >= MaximumAliases)
                return MailOutcome.LimitReached;
            await ExecuteAsync(scope, "INSERT INTO mail_aliases(tenant_id, id, service_id) VALUES (@tenant, @id, @service)", ct,
                ("tenant", actor.TenantId), ("id", id), ("service", service));
            await ExecuteAsync(scope,
                "INSERT INTO mail_addresses(address, tenant_id, domain_id, alias_id) VALUES (@address, @tenant, @domain, @id)",
                ct, ("address", address), ("tenant", actor.TenantId), ("domain", alias.DomainId), ("id", id));
            return await SetTargetsAsync(scope, actor, id, targets, ct);
        }, ct);
        return (outcome, id);
    }

    public Task<MailOutcome> UpdateAliasAsync(MembershipActor actor, Guid id, bool enabled, IReadOnlyList<Guid> mailboxIds, CancellationToken ct)
    {
        var targets = mailboxIds?.Distinct().ToArray() ?? [];
        if (targets.Length is < 1 or > MaximumTargets) return Task.FromResult(MailOutcome.Invalid);
        return ChangeAsync(actor, "alias.changed", id, async scope =>
        {
            if (await ExecuteAsync(scope, "UPDATE mail_aliases SET enabled = @enabled WHERE tenant_id = @tenant AND id = @id",
                    ct, ("tenant", actor.TenantId), ("id", id), ("enabled", enabled)) != 1) return MailOutcome.NotFound;
            await ExecuteAsync(scope, "DELETE FROM mail_alias_targets WHERE tenant_id = @tenant AND alias_id = @id",
                ct, ("tenant", actor.TenantId), ("id", id));
            return await SetTargetsAsync(scope, actor, id, targets, ct);
        }, ct);
    }

    public Task<MailOutcome> DeleteAliasAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        ChangeAsync(actor, "alias.deleted", id, async scope =>
        {
            (string, object)[] ids = [("tenant", actor.TenantId), ("id", id)];
            await ExecuteAsync(scope,
                "UPDATE mail_addresses SET alias_id = NULL, released_at = clock_timestamp() WHERE tenant_id = @tenant AND alias_id = @id",
                ct, ids);
            return await ExecuteAsync(scope, "DELETE FROM mail_aliases WHERE tenant_id = @tenant AND id = @id", ct, ids) == 1
                ? MailOutcome.Success : MailOutcome.NotFound;
        }, ct);

    public Task<(MailOutcome Outcome, IReadOnlyList<MailPrincipalView> Principals)> ListPrincipalsAsync(MembershipActor actor, CancellationToken ct) =>
        ListAsync(actor, $"""
            SELECT id, login, display_name, enabled FROM mail_principals WHERE tenant_id = @tenant
            ORDER BY login LIMIT {MaximumPrincipals}
            """, reader => new MailPrincipalView(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)), ct);

    public async Task<(MailOutcome Outcome, Guid Id)> CreatePrincipalAsync(MembershipActor actor, string? login, string? displayName,
        CancellationToken ct)
    {
        var name = DisplayName(displayName);
        var normalized = login?.Trim().ToLowerInvariant();
        if (name is null || normalized is null || normalized.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(normalized[0]) ||
            !normalized.All(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '_' or '@' or '+' or '-'))
            return (MailOutcome.Invalid, default);
        var id = Guid.NewGuid();
        var outcome = await ChangeAsync(actor, "user.created", id, async scope =>
        {
            if (await CountAsync(scope, "SELECT count(*) FROM mail_principals WHERE tenant_id = @tenant", actor, ct) >= MaximumPrincipals)
                return MailOutcome.LimitReached;
            return await ExecuteAsync(scope, """
                INSERT INTO mail_principals(tenant_id, id, login, display_name) VALUES (@tenant, @id, @login, @name)
                ON CONFLICT (tenant_id, login) DO NOTHING
                """, ct, ("tenant", actor.TenantId), ("id", id), ("login", normalized), ("name", name)) == 1
                ? MailOutcome.Success : MailOutcome.AlreadyExists;
        }, ct);
        return (outcome, id);
    }

    public Task<MailOutcome> UpdatePrincipalAsync(MembershipActor actor, Guid id, string? displayName, bool enabled, CancellationToken ct)
    {
        if (DisplayName(displayName) is not { } name) return Task.FromResult(MailOutcome.Invalid);
        return ChangeAsync(actor, enabled ? "user.changed" : "user.disabled", id, async scope =>
            await ExecuteAsync(scope, "UPDATE mail_principals SET display_name = @name, enabled = @enabled WHERE tenant_id = @tenant AND id = @id",
                ct, ("tenant", actor.TenantId), ("id", id), ("name", name), ("enabled", enabled)) == 1
                ? MailOutcome.Success : MailOutcome.NotFound, ct);
    }

    public async Task<(MailOutcome Outcome, IReadOnlyList<MailAppPasswordView> Passwords)> ListAppPasswordsAsync(
        MembershipActor actor, Guid principalId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (MailOutcome.Forbidden, []);
        if (!await PrincipalExistsAsync(scope, actor, principalId, ct)) return (MailOutcome.NotFound, []);
        return (MailOutcome.Success, await QueryAsync(scope, """
            SELECT id, name, scopes, created_at, expires_at, revoked_at, last_used_at, last_used_protocol FROM mail_app_passwords
            WHERE tenant_id = @tenant AND principal_id = @principal ORDER BY (revoked_at IS NOT NULL), created_at DESC LIMIT 100
            """, reader => new MailAppPasswordView(reader.GetGuid(0), reader.GetString(1),
            MailScopeNames.Names((MailScopes)reader.GetInt16(2)), reader.GetFieldValue<DateTimeOffset>(3), Time(reader, 4),
            Time(reader, 5), Time(reader, 6), reader.IsDBNull(7) ? null : reader.GetString(7)),
            ct, ("tenant", actor.TenantId), ("principal", principalId)));
    }

    public async Task<(MailOutcome Outcome, Guid Id, string? Password)> CreateAppPasswordAsync(MembershipActor actor,
        Guid principalId, string? name, MailScopes scopes, int? expiresInDays, CancellationToken ct)
    {
        if (DisplayName(name) is not { } label || scopes == MailScopes.None || expiresInDays is < 1 or > 3650)
            return (MailOutcome.Invalid, default, null);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        // The notice is stored first: the password exists only together with it in the user's Inbox.
        var (prepared, notice) = await StoreNoticeAsync(actor, principalId,
            AccessNotice.Issued(label, scopes, now, expiresInDays is { } days ? now.AddDays(days) : null),
            scope => CanIssueAsync(scope, actor, principalId, ct), ct);
        if (prepared != MailOutcome.Success) return (prepared, default, null);
        NewAppPassword? created = null;
        var outcome = await ChangeAsync(actor, "app_password.issued", id, async scope =>
        {
            var allowed = await CanIssueAsync(scope, actor, principalId, ct);
            if (allowed != MailOutcome.Success) return allowed;
            created = AppPassword.Create();
            await ExecuteAsync(scope, """
                INSERT INTO mail_app_passwords(tenant_id, id, principal_id, name, selector, salt, iterations, digest, scopes, expires_at)
                VALUES (@tenant, @id, @principal, @name, @selector, @salt, @iterations, @digest, @scopes,
                    clock_timestamp() + make_interval(days => @days))
                """, ct, ("tenant", actor.TenantId), ("id", id), ("principal", principalId), ("name", label),
                ("selector", created.Selector), ("salt", created.Salt), ("iterations", created.Iterations), ("digest", created.Digest),
                ("scopes", (short)scopes), ("days", Nullable(NpgsqlDbType.Integer, expiresInDays)));
            return await DeliverNoticeAsync(scope, actor, principalId, notice!, ct)
                ? MailOutcome.Success : MailOutcome.UserWithoutMailbox;
        }, ct);
        return (outcome, id, outcome == MailOutcome.Success ? created!.Text : null);
    }

    private static async Task<MailOutcome> CanIssueAsync(TenantTransaction scope, MembershipActor actor, Guid principalId,
        CancellationToken ct)
    {
        if (!await PrincipalExistsAsync(scope, actor, principalId, ct)) return MailOutcome.NotFound;
        return await QueryAsync(scope, """
                SELECT count(*) FROM mail_app_passwords WHERE tenant_id = @tenant AND principal_id = @principal
                    AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > clock_timestamp())
                """, reader => reader.GetInt64(0), ct, ("tenant", actor.TenantId), ("principal", principalId))
            is [>= MaximumAppPasswords] ? MailOutcome.LimitReached : MailOutcome.Success;
    }

    public async Task<MailOutcome> RevokeAppPasswordAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        Guid principal = default;
        var name = "";
        var outcome = await ChangeAsync(actor, "app_password.revoked", id, async scope =>
        {
            var revoked = await QueryAsync(scope, """
                UPDATE mail_app_passwords SET revoked_at = clock_timestamp()
                WHERE tenant_id = @tenant AND id = @id AND revoked_at IS NULL RETURNING principal_id, name
                """, reader => (Principal: reader.GetGuid(0), Name: reader.GetString(1)),
                ct, ("tenant", actor.TenantId), ("id", id));
            if (revoked.Count != 1) return MailOutcome.NotFound;
            (principal, name) = revoked[0];
            return MailOutcome.Success;
        }, ct);
        // Told afterwards: a notice that cannot be written never keeps a password alive.
        if (outcome == MailOutcome.Success) await TellRevokedAsync(actor, principal, name, ct);
        return outcome;
    }

    private async Task TellRevokedAsync(MembershipActor actor, Guid principal, string name, CancellationToken ct)
    {
        try
        {
            var (prepared, notice) = await StoreNoticeAsync(actor, principal,
                AccessNotice.Revoked(name, DateTimeOffset.UtcNow), _ => Task.FromResult(MailOutcome.Success), ct);
            if (prepared != MailOutcome.Success) return;
            await using var scope = await database.OpenAsync(actor.TenantId, ct);
            if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return;
            if (await DeliverNoticeAsync(scope, actor, principal, notice!, ct)) await scope.Transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is NpgsqlException or IOException or OperationCanceledException)
        {
            logger?.LogWarning("The notice of a revoked app password was not delivered: {Error}.", ex.GetType().Name);
        }
    }

    /// <summary>Records and writes the message of a notice; nothing is visible to the user until it is delivered.</summary>
    private async Task<(MailOutcome, StoredNotice?)> StoreNoticeAsync(MembershipActor actor, Guid principalId,
        AccessNotice notice, Func<TenantTransaction, Task<MailOutcome>> check, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        string? address;
        await using (var scope = await database.OpenAsync(actor.TenantId, ct))
        {
            if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (MailOutcome.Forbidden, null);
            var allowed = await check(scope);
            if (allowed != MailOutcome.Success) return (allowed, null);
            address = (await QueryAsync(scope, "SELECT rystem_mail_notice_prepare(@tenant, @principal, @content)",
                reader => reader.IsDBNull(0) ? null : reader.GetString(0), ct,
                ("tenant", actor.TenantId), ("principal", principalId), ("content", id)))[0];
            if (address is null) return (MailOutcome.UserWithoutMailbox, null);
            if (content is null) return (MailOutcome.NoticeUnavailable, null);
            await scope.Transaction.CommitAsync(ct);
        }
        return await NoticeContent.WriteAsync(content!, actor.TenantId, id, notice, address, ct) is { } stored
            ? (MailOutcome.Success, stored) : (MailOutcome.NoticeUnavailable, null);
    }

    private static async Task<bool> DeliverNoticeAsync(TenantTransaction scope, MembershipActor actor, Guid principalId,
        StoredNotice notice, CancellationToken ct) => (await QueryAsync(scope,
        "SELECT rystem_mail_notice_deliver(@tenant, @principal, @content, @length, @sha256, @envelope, @metadata)",
        reader => reader.GetInt32(0), ct, ("tenant", actor.TenantId), ("principal", principalId),
        ("content", notice.Content.Key.ContentId), ("length", notice.Content.Length), ("sha256", notice.Content.Sha256),
        ("envelope", notice.Content.Envelope),
        ("metadata", new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = notice.Metadata })))[0] > 0;

    private static Task<bool> PrincipalExistsAsync(TenantTransaction scope, MembershipActor actor, Guid id, CancellationToken ct) =>
        ExistsAsync(scope, "SELECT 1 FROM mail_principals WHERE tenant_id = @tenant AND id = @id",
            ct, ("tenant", actor.TenantId), ("id", id));

    private static DateTimeOffset? Time(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetFieldValue<DateTimeOffset>(index);

    public async Task<(MailOutcome Outcome, MailSettingsView? Settings)> ReadSettingsAsync(MembershipActor actor, CancellationToken ct)
    {
        var (outcome, rows) = await ListAsync(actor, """
            SELECT malware_scan, max_message_bytes, dmarc_reject_to_junk, allowed_senders, blocked_senders, default_quota_bytes,
                default_quota_messages, trash_junk_days, retention_days, accept_per_minute, version
            FROM mail_settings WHERE tenant_id = @tenant
            """, reader => new MailSettingsView(reader.GetInt16(0) == 1, reader.GetInt32(1), reader.GetBoolean(2),
            reader.GetFieldValue<string[]>(3), reader.GetFieldValue<string[]>(4), reader.GetInt64(5), reader.GetInt64(6),
            reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.GetInt32(9), reader.GetInt64(10)), ct);
        if (outcome != MailOutcome.Success) return (outcome, null);
        return (outcome, rows.FirstOrDefault() ?? new(true, 26_214_400, false, [], [], 10_737_418_240, 1_000_000, 30, null, 200, 0));
    }

    public Task<MailOutcome> SaveSettingsAsync(MembershipActor actor, MailSettingsView settings, CancellationToken ct)
    {
        var allowed = Senders(settings.AllowedSenders);
        var blocked = Senders(settings.BlockedSenders);
        if (allowed is null || blocked is null || settings.MaxMessageBytes is < 1_048_576 or > 75_497_472 ||
            settings.DefaultQuotaBytes is < MebiByte or > MaximumQuotaBytes || settings.DefaultQuotaMessages is < 1 or > 10_000_000 ||
            settings.TrashJunkDays is < 1 or > 3650 || settings.RetentionDays is < 30 or > 36_500 ||
            settings.AcceptPerMinute is < 1 or > 10_000 || settings.Version < 0)
            return Task.FromResult(MailOutcome.Invalid);
        return ChangeAsync(actor, "settings.changed", actor.TenantId, async scope =>
        {
            var current = await QueryAsync(scope, "SELECT version FROM mail_settings WHERE tenant_id = @tenant",
                reader => reader.GetInt64(0), ct, ("tenant", actor.TenantId));
            if ((current.Count == 0 ? 0 : current[0]) != settings.Version) return MailOutcome.VersionConflict;
            await ExecuteAsync(scope, """
                INSERT INTO mail_settings(tenant_id, malware_scan, max_message_bytes, dmarc_reject_to_junk, allowed_senders,
                    blocked_senders, default_quota_bytes, default_quota_messages, trash_junk_days, retention_days, accept_per_minute)
                VALUES (@tenant, @scan, @bytes, @junk, @allowed, @blocked, @quota, @messages, @bin, @retention, @rate)
                ON CONFLICT (tenant_id) DO UPDATE SET malware_scan = @scan, max_message_bytes = @bytes, dmarc_reject_to_junk = @junk,
                    allowed_senders = @allowed, blocked_senders = @blocked, default_quota_bytes = @quota,
                    default_quota_messages = @messages, trash_junk_days = @bin, retention_days = @retention,
                    accept_per_minute = @rate, version = mail_settings.version + 1
                """, ct, ("tenant", actor.TenantId), ("scan", (short)(settings.MalwareScanRequired ? 1 : 0)),
                ("bytes", settings.MaxMessageBytes), ("junk", settings.DmarcRejectToJunk), ("allowed", allowed), ("blocked", blocked),
                ("quota", settings.DefaultQuotaBytes), ("messages", settings.DefaultQuotaMessages), ("bin", settings.TrashJunkDays),
                ("retention", Nullable(NpgsqlDbType.Integer, settings.RetentionDays)), ("rate", settings.AcceptPerMinute));
            return MailOutcome.Success;
        }, ct);
    }

    // A rule names one address or one domain.
    private static string[]? Senders(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count > MaximumSenderRules) return null;
        var result = new List<string>();
        foreach (var value in values)
        {
            var normal = value?.Trim() is { Length: > 0 } text
                ? text.Contains('@') ? RecipientAddress.TryParse(text)?.Value : HostName.Normalize(text) : null;
            if (normal is null) return null;
            if (!result.Contains(normal)) result.Add(normal);
        }
        return result.ToArray();
    }

    private static string? DisplayName(string? value) =>
        value?.Trim() is { Length: > 0 and <= 100 } name && !name.Any(char.IsControl) ? name : null;

    private static MailboxView Mailbox(NpgsqlDataReader reader) => new(reader.GetGuid(0), (MailboxKind)reader.GetInt16(1),
        reader.GetString(2), reader.GetString(3), Id(reader, 4), reader.GetBoolean(5), reader.GetBoolean(6), reader.GetInt64(7),
        reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10), reader.IsDBNull(11) ? null : reader.GetInt32(11),
        reader.GetGuid(12));

    private static Guid? Id(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetGuid(index);

    private static NpgsqlParameter Nullable<T>(NpgsqlDbType type, T? value) where T : struct =>
        new() { NpgsqlDbType = type, Value = (object?)value ?? DBNull.Value };

    /// <returns>With the address, the service of its domain: what is created for it belongs to that one.</returns>
    private static async Task<(MailOutcome, string, Guid)> ClaimAddressAsync(TenantTransaction scope, MembershipActor actor,
        Guid domainId, string? localPart, bool reuse, CancellationToken ct)
    {
        var domain = await DomainAsync(scope, actor, domainId, ct);
        if (domain is null) return (MailOutcome.NotFound, "", default);
        if (await ServiceAreas.StateAsync(scope, actor.TenantId, domain.Value.Service, ct) == ServiceAreaState.Archived)
            return (MailOutcome.ServiceArchived, "", default);
        if (!domain.Value.Claimed) return (MailOutcome.DomainUnavailable, "", default);
        var address = localPart is null || localPart.Contains('@') ? null
            : RecipientAddress.TryParse(localPart.Trim() + "@" + domain.Value.Name);
        if (address is null) return (MailOutcome.AddressInvalid, "", default);
        var existing = await QueryAsync(scope, """
            SELECT released_at IS NULL, released_at > clock_timestamp() - interval '720 hours' FROM mail_addresses
            WHERE tenant_id = @tenant AND address = @address
            """, reader => (InUse: reader.GetBoolean(0), Recent: !reader.IsDBNull(1) && reader.GetBoolean(1)),
            ct, ("tenant", actor.TenantId), ("address", address.Value));
        if (existing.Count > 0)
        {
            if (existing[0].InUse) return (MailOutcome.AlreadyExists, "", default);
            if (existing[0].Recent && !reuse) return (MailOutcome.AddressReserved, "", default);
            await ExecuteAsync(scope, "DELETE FROM mail_addresses WHERE tenant_id = @tenant AND address = @address",
                ct, ("tenant", actor.TenantId), ("address", address.Value));
        }
        return (MailOutcome.Success, address.Value, domain.Value.Service);
    }

    private static async Task<(string Name, bool Claimed, bool Verified, Guid Service)?> DomainAsync(TenantTransaction scope,
        MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        var rows = await QueryAsync(scope, """
            SELECT name, claimed, COALESCE(verified_until > statement_timestamp(), false) AND enabled, service_id FROM email_domains
            WHERE tenant_id = @tenant AND id = @id AND NOT retired
            """, reader => (reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetGuid(3)),
            ct, ("tenant", actor.TenantId), ("id", domainId));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>With a service, a mailbox of another one is like one that does not exist.</summary>
    private static Task<bool> UsableMailboxAsync(TenantTransaction scope, MembershipActor actor, Guid id, Guid? serviceId,
        CancellationToken ct) => ExistsAsync(scope, """
            SELECT 1 FROM mail_mailboxes WHERE tenant_id = @tenant AND id = @id AND enabled AND deleted_at IS NULL
                AND (@service IS NULL OR service_id = @service)
            """, ct, ("tenant", actor.TenantId), ("id", id), ("service", Nullable(NpgsqlDbType.Uuid, serviceId)));

    private static async Task<MailOutcome> SetTargetsAsync(TenantTransaction scope, MembershipActor actor, Guid aliasId,
        Guid[] targets, CancellationToken ct)
    {
        var service = (await QueryAsync(scope, "SELECT service_id FROM mail_aliases WHERE tenant_id = @tenant AND id = @id",
            reader => reader.GetGuid(0), ct, ("tenant", actor.TenantId), ("id", aliasId))).Single();
        foreach (var target in targets)
        {
            if (!await UsableMailboxAsync(scope, actor, target, service, ct)) return MailOutcome.NotFound;
            await ExecuteAsync(scope, "INSERT INTO mail_alias_targets(tenant_id, alias_id, mailbox_id) VALUES (@tenant, @alias, @mailbox)",
                ct, ("tenant", actor.TenantId), ("alias", aliasId), ("mailbox", target));
        }
        return MailOutcome.Success;
    }

    private async Task<(MailOutcome, IReadOnlyList<T>)> ListAsync<T>(MembershipActor actor, string sql,
        Func<NpgsqlDataReader, T> read, CancellationToken ct, params (string Name, object Value)[] filters)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (MailOutcome.Forbidden, []);
        return (MailOutcome.Success, await QueryAsync(scope, sql, read, ct, [("tenant", actor.TenantId), .. filters]));
    }

    /// <summary>One audited change: committed only when it succeeds.</summary>
    private async Task<MailOutcome> ChangeAsync(MembershipActor actor, string action, Guid subject,
        Func<TenantTransaction, Task<MailOutcome>> change, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return MailOutcome.Forbidden;
        try
        {
            var outcome = await change(scope);
            if (outcome != MailOutcome.Success) return outcome;
            await ExecuteAsync(scope, """
                INSERT INTO mail_audit(tenant_id, actor_administrator_id, action, subject_id)
                VALUES (@tenant, @actor, @action, @subject)
                """, ct, ("tenant", actor.TenantId), ("actor", actor.AdministratorId), ("action", action), ("subject", subject));
            await scope.Transaction.CommitAsync(ct);
            return MailOutcome.Success;
        }
        // Another organization holds the name: nothing about it is told.
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return MailOutcome.AlreadyExists; }
    }

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        foreach (var (name, value) in parameters)
        {
            if (value is NpgsqlParameter typed)
            {
                typed.ParameterName = name;
                command.Parameters.Add(typed);
            }
            else command.Parameters.AddWithValue(name, value);
        }
        return command;
    }

    private static async Task<int> ExecuteAsync(TenantTransaction scope, string sql, CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = Command(scope, sql, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> ExistsAsync(TenantTransaction scope, string sql, CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = Command(scope, sql, parameters);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<long> CountAsync(TenantTransaction scope, string sql, MembershipActor actor, CancellationToken ct)
    {
        await using var command = Command(scope, sql, [("tenant", actor.TenantId)]);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<IReadOnlyList<T>> QueryAsync<T>(TenantTransaction scope, string sql, Func<NpgsqlDataReader, T> read,
        CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(scope, sql, parameters);
        var result = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(read(reader));
        return result;
    }
}
