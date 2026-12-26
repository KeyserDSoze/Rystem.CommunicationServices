using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Identity providers, linked identities and one-time codes, on the tenant role (009).</summary>
public sealed partial class PostgresMailDirectory : IMailIdentityDirectory
{
    private const int MaximumProviders = 3;

    public Task<(MailOutcome Outcome, IReadOnlyList<IdentityProviderView> Providers)> ListProvidersAsync(MembershipActor actor,
        CancellationToken ct) => ListAsync(actor, """
            SELECT id, name, issuer, client_id, audiences, required_scope, algorithms, link_by_email, enabled
            FROM mail_identity_providers WHERE tenant_id = @tenant ORDER BY name, id
            """, reader => new IdentityProviderView(reader.GetGuid(0), new(reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<string[]>(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetFieldValue<string[]>(6), reader.GetBoolean(7),
            reader.GetBoolean(8))), ct);

    public async Task<(MailOutcome Outcome, Guid Id)> CreateProviderAsync(MembershipActor actor, IdentityProviderSettings? settings,
        CancellationToken ct)
    {
        if (IdentityProviderSettings.Normalize(settings) is not { } provider) return (MailOutcome.Invalid, default);
        var id = Guid.NewGuid();
        var outcome = await ChangeAsync(actor, "identity_provider.created", id, async scope =>
        {
            if (await ExistsAsync(scope, "SELECT 1 FROM mail_identity_providers WHERE tenant_id = @tenant AND issuer = @issuer",
                    ct, ("tenant", actor.TenantId), ("issuer", provider.Issuer))) return MailOutcome.AlreadyExists;
            if (await CountAsync(scope, "SELECT count(*) FROM mail_identity_providers WHERE tenant_id = @tenant", actor, ct)
                >= MaximumProviders) return MailOutcome.LimitReached;
            await ExecuteAsync(scope, """
                INSERT INTO mail_identity_providers(tenant_id, id, name, issuer, client_id, audiences, required_scope,
                    algorithms, link_by_email, enabled)
                VALUES (@tenant, @id, @name, @issuer, @client, @audiences, @scope, @algorithms, @email, @enabled)
                """, ct, [("tenant", actor.TenantId), ("id", id), ("issuer", provider.Issuer), .. Values(provider)]);
            return MailOutcome.Success;
        }, ct);
        return (outcome, id);
    }

    public Task<MailOutcome> UpdateProviderAsync(MembershipActor actor, Guid id, IdentityProviderSettings? settings,
        CancellationToken ct)
    {
        if (IdentityProviderSettings.Normalize(settings) is not { } provider) return Task.FromResult(MailOutcome.Invalid);
        return ChangeAsync(actor, "identity_provider.changed", id, async scope =>
        {
            var issuer = await QueryAsync(scope, "SELECT issuer FROM mail_identity_providers WHERE tenant_id = @tenant AND id = @id",
                reader => reader.GetString(0), ct, ("tenant", actor.TenantId), ("id", id));
            if (issuer.Count == 0) return MailOutcome.NotFound;
            // The issuer is what the linked identities mean: another one is another provider.
            if (issuer[0] != provider.Issuer) return MailOutcome.Invalid;
            await ExecuteAsync(scope, """
                UPDATE mail_identity_providers SET name = @name, client_id = @client, audiences = @audiences,
                    required_scope = @scope, algorithms = @algorithms, link_by_email = @email, enabled = @enabled
                WHERE tenant_id = @tenant AND id = @id
                """, ct, [("tenant", actor.TenantId), ("id", id), .. Values(provider)]);
            return MailOutcome.Success;
        }, ct);
    }

    private static (string, object)[] Values(IdentityProviderSettings provider) =>
    [
        ("name", provider.Name), ("client", Text(provider.ClientId)), ("audiences", provider.Audiences.ToArray()),
        ("scope", Text(provider.RequiredScope)), ("algorithms", provider.Algorithms.ToArray()),
        ("email", provider.LinkByEmail), ("enabled", provider.Enabled)
    ];

    private static NpgsqlParameter Text(string? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    public Task<MailOutcome> DeleteProviderAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        ChangeAsync(actor, "identity_provider.removed", id, async scope =>
            await ExecuteAsync(scope, "DELETE FROM mail_identity_providers WHERE tenant_id = @tenant AND id = @id",
                ct, ("tenant", actor.TenantId), ("id", id)) == 1 ? MailOutcome.Success : MailOutcome.NotFound, ct);

    public async Task<(MailOutcome Outcome, string? Code, DateTimeOffset Expires)> CreateInvitationAsync(MembershipActor actor,
        Guid principalId, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var expires = now + UserInvitation.Lifetime;
        async Task<MailOutcome> Known(TenantTransaction scope) =>
            await PrincipalExistsAsync(scope, actor, principalId, ct) ? MailOutcome.Success : MailOutcome.NotFound;
        var (prepared, notice) = await StoreNoticeAsync(actor, principalId, AccessNotice.InvitationCreated(now, expires), Known, ct);
        if (prepared != MailOutcome.Success) return (prepared, null, default);
        var created = UserInvitation.Create();
        var outcome = await ChangeAsync(actor, "invitation.created", id, async scope =>
        {
            var known = await Known(scope);
            if (known != MailOutcome.Success) return known;
            // Older codes stop working, and so do the sessions they opened.
            await ExecuteAsync(scope, """
                UPDATE mail_user_invitations SET revoked_at = clock_timestamp()
                WHERE tenant_id = @tenant AND principal_id = @principal AND revoked_at IS NULL
                """, ct, ("tenant", actor.TenantId), ("principal", principalId));
            await ExecuteAsync(scope, """
                INSERT INTO mail_user_invitations(tenant_id, id, principal_id, digest, created_by, expires_at)
                VALUES (@tenant, @id, @principal, @digest, @actor, @expires)
                """, ct, ("tenant", actor.TenantId), ("id", id), ("principal", principalId), ("digest", created.Digest),
                ("actor", actor.AdministratorId), ("expires", expires));
            return await DeliverNoticeAsync(scope, actor, principalId, notice!, ct)
                ? MailOutcome.Success : MailOutcome.UserWithoutMailbox;
        }, ct);
        return outcome == MailOutcome.Success ? (outcome, created.Code, expires) : (outcome, null, default);
    }

    public async Task<(MailOutcome Outcome, IReadOnlyList<IdentityLinkView> Links)> ListLinksAsync(MembershipActor actor,
        Guid principalId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (MailOutcome.Forbidden, []);
        if (!await PrincipalExistsAsync(scope, actor, principalId, ct)) return (MailOutcome.NotFound, []);
        return (MailOutcome.Success, await QueryAsync(scope, """
            SELECT l.id, l.provider_id, p.name, l.subject, l.created_by, l.created_at, l.last_used_at
            FROM mail_identity_links l JOIN mail_identity_providers p ON p.tenant_id = l.tenant_id AND p.id = l.provider_id
            WHERE l.tenant_id = @tenant AND l.principal_id = @principal ORDER BY p.name, l.created_at
            """, reader => new IdentityLinkView(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), Time(reader, 6)),
            ct, ("tenant", actor.TenantId), ("principal", principalId)));
    }

    public async Task<(MailOutcome Outcome, Guid Id)> LinkAsync(MembershipActor actor, Guid principalId, Guid providerId,
        string? subject, CancellationToken ct)
    {
        if (subject?.Trim() is not { Length: > 0 and <= 255 } identity || identity.Any(char.IsControl))
            return (MailOutcome.Invalid, default);
        var id = Guid.NewGuid();
        var issuer = "";
        async Task<MailOutcome> Known(TenantTransaction scope)
        {
            var found = await QueryAsync(scope, "SELECT issuer FROM mail_identity_providers WHERE tenant_id = @tenant AND id = @id",
                reader => reader.GetString(0), ct, ("tenant", actor.TenantId), ("id", providerId));
            if (found.Count == 0 || !await PrincipalExistsAsync(scope, actor, principalId, ct)) return MailOutcome.NotFound;
            issuer = found[0];
            return await ExistsAsync(scope, """
                    SELECT 1 FROM mail_identity_links WHERE tenant_id = @tenant AND provider_id = @provider
                        AND (principal_id = @principal OR subject = @subject)
                    """, ct, ("tenant", actor.TenantId), ("provider", providerId), ("principal", principalId), ("subject", identity))
                ? MailOutcome.AlreadyExists : MailOutcome.Success;
        }
        await using (var scope = await database.OpenAsync(actor.TenantId, ct))
        {
            if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (MailOutcome.Forbidden, default);
            var known = await Known(scope);
            if (known != MailOutcome.Success) return (known, default);
        }
        var (prepared, notice) = await StoreNoticeAsync(actor, principalId,
            AccessNotice.IdentityLinked(issuer, DateTimeOffset.UtcNow, byAdministrator: true), Known, ct);
        if (prepared != MailOutcome.Success) return (prepared, default);
        var outcome = await ChangeAsync(actor, "identity.linked", id, async scope =>
        {
            var known = await Known(scope);
            if (known != MailOutcome.Success) return known;
            await ExecuteAsync(scope, """
                INSERT INTO mail_identity_links(tenant_id, id, principal_id, provider_id, subject, created_by)
                VALUES (@tenant, @id, @principal, @provider, @subject, 'administrator')
                """, ct, ("tenant", actor.TenantId), ("id", id), ("principal", principalId), ("provider", providerId),
                ("subject", identity));
            return await DeliverNoticeAsync(scope, actor, principalId, notice!, ct)
                ? MailOutcome.Success : MailOutcome.UserWithoutMailbox;
        }, ct);
        return (outcome, id);
    }

    public Task<MailOutcome> UnlinkAsync(MembershipActor actor, Guid linkId, CancellationToken ct) =>
        ChangeAsync(actor, "identity.unlinked", linkId, async scope =>
            await ExecuteAsync(scope, "DELETE FROM mail_identity_links WHERE tenant_id = @tenant AND id = @id",
                ct, ("tenant", actor.TenantId), ("id", linkId)) == 1 ? MailOutcome.Success : MailOutcome.NotFound, ct);
}
