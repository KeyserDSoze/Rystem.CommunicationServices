using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>PostgresMailUser: the mail settings page on a role that runs functions and reads no table (009-FR-031).</summary>
public sealed class PostgresMailUser(NpgsqlDataSource source, IContentStore? content, TimeProvider clock)
    : IMailUserStore, IAsyncDisposable
{
    private const int MaximumName = 100;

    public Task ValidateAsync(CancellationToken ct) => PostgresMailRoleGuard.ValidateUserAsync(source, ct);

    public async Task<IReadOnlyList<MailUserProvider>> ProvidersAsync(string domain, CancellationToken ct) =>
        (await PostgresTokenDirectory.ProvidersAsync(source, domain, ct))
            .Select(x => new MailUserProvider(x.Rules, x.Name, x.LinkByEmail)).ToArray();

    public async Task<bool> ReserveAsync(ThrottleKeys keys, CancellationToken ct) =>
        await ScalarAsync("SELECT rystem_mail_auth_reserve($1, $2, $3)", ct, keys.Pair, keys.Source, keys.Account) is true;

    public Task RefundAsync(ThrottleKeys keys, CancellationToken ct) =>
        ScalarAsync("SELECT rystem_mail_auth_refund($1, $2, $3)", ct, keys.Pair, keys.Source, keys.Account);

    public Task SucceededAsync(ThrottleKeys keys, CancellationToken ct) =>
        ScalarAsync("SELECT rystem_mail_auth_succeeded($1, $2, $3, $4, $5, $6)", ct, keys.Pair, keys.Source, keys.Account,
            Guid.Empty, Guid.Empty, "web");

    public async Task<bool> RedeemInvitationAsync(string address, byte[] codeDigest, byte[] sessionDigest, CancellationToken ct) =>
        await ScalarAsync("SELECT rystem_mail_user_invited($1, $2, $3)", ct, address, codeDigest, sessionDigest) is true;

    public Task SaveAttemptAsync(byte[] stateDigest, OidcAttempt attempt, CancellationToken ct) =>
        ScalarAsync("SELECT rystem_mail_user_attempt($1, $2, $3, $4, $5, $6)", ct, stateDigest, attempt.TenantId,
            attempt.ProviderId, attempt.Address, attempt.Nonce, attempt.Verifier);

    public async Task<OidcAttempt?> TakeAttemptAsync(byte[] stateDigest, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_mail_user_attempt_take($1)", stateDigest);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)) : null;
    }

    public async Task<bool> OpenSessionAsync(string address, Guid providerId, string subject, byte[] sessionDigest,
        CancellationToken ct) =>
        await ScalarAsync("SELECT rystem_mail_user_session_open($1, $2, $3, $4)", ct, address, providerId, subject,
            sessionDigest) is true;

    public async Task<bool> LinkByEmailAsync(string address, Guid providerId, string subject, string issuer,
        byte[] sessionDigest, CancellationToken ct)
    {
        if (content is null) return false;
        var id = Guid.NewGuid();
        if (await PrepareAsync("SELECT * FROM rystem_mail_user_link_prepare($1, $2, $3, $4)", ct, address, providerId, subject, id)
            is not { } target) return false;
        var notice = AccessNotice.IdentityLinked(issuer, clock.GetUtcNow(), byAdministrator: false);
        if (await NoticeContent.WriteAsync(content, target.Tenant, id, notice, target.Address, ct) is not { } stored) return false;
        return await ScalarAsync("SELECT rystem_mail_user_link_by_email($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)", ct,
            address, providerId, subject, Guid.NewGuid(), sessionDigest, id, stored.Content.Length, stored.Content.Sha256,
            stored.Content.Envelope, Json(stored.Metadata)) is true;
    }

    public async Task<MailUserSession?> SessionAsync(byte[] sessionDigest, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_mail_user_session($1)", sessionDigest);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetFieldValue<DateTimeOffset>(3)) : null;
    }

    public Task EndAsync(byte[] sessionDigest, CancellationToken ct) =>
        ScalarAsync("SELECT rystem_mail_user_end($1)", ct, sessionDigest);

    public async Task<IReadOnlyList<MailAppPasswordView>> PasswordsAsync(byte[] sessionDigest, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_mail_user_passwords($1)", sessionDigest);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<MailAppPasswordView>();
        DateTimeOffset? Time(int index) => reader.IsDBNull(index) ? null : reader.GetFieldValue<DateTimeOffset>(index);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), MailScopeNames.Names((MailScopes)reader.GetInt16(2)),
                reader.GetFieldValue<DateTimeOffset>(3), Time(4), Time(5), Time(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        return result;
    }

    public async Task<(MailOutcome Outcome, Guid Id, string? Password)> CreatePasswordAsync(byte[] sessionDigest, string? name,
        MailScopes scopes, int? expiresInDays, bool invited, CancellationToken ct)
    {
        if (name?.Trim() is not { Length: > 0 and <= MaximumName } label || label.Any(char.IsControl) ||
            scopes == MailScopes.None || expiresInDays is < 1 or > 3650) return (MailOutcome.Invalid, default, null);
        if (content is null) return (MailOutcome.NoticeUnavailable, default, null);
        var contentId = Guid.NewGuid();
        if (await PrepareAsync("SELECT * FROM rystem_mail_user_notice_prepare($1, $2)", ct, sessionDigest, contentId)
            is not { } target) return (MailOutcome.NoticeUnavailable, default, null);
        if (target.Tenant == Guid.Empty) return (MailOutcome.LimitReached, default, null);
        var now = clock.GetUtcNow();
        var notice = AccessNotice.SelfIssued(label, scopes, now, expiresInDays is { } days ? now.AddDays(days) : null, invited);
        if (await NoticeContent.WriteAsync(content, target.Tenant, contentId, notice, target.Address, ct) is not { } stored)
            return (MailOutcome.NoticeUnavailable, default, null);
        var created = AppPassword.Create();
        var id = Guid.NewGuid();
        var status = await ScalarAsync(
            "SELECT rystem_mail_user_password_add($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)", ct,
            sessionDigest, id, label, created.Selector, created.Salt, created.Iterations, created.Digest, (short)scopes,
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = (object?)expiresInDays ?? DBNull.Value },
            contentId, stored.Content.Length, stored.Content.Sha256, stored.Content.Envelope, Json(stored.Metadata));
        return status switch
        {
            0 => (MailOutcome.Success, id, created.Text),
            1 => (MailOutcome.Forbidden, default, null),
            2 => (MailOutcome.LimitReached, default, null),
            _ => (MailOutcome.NoticeUnavailable, default, null)
        };
    }

    public async Task<MailOutcome> RevokePasswordAsync(byte[] sessionDigest, Guid id, CancellationToken ct) =>
        await ScalarAsync("SELECT rystem_mail_user_password_revoke($1, $2)", ct, sessionDigest, id) switch
        {
            0 => MailOutcome.Success,
            1 => MailOutcome.Forbidden,
            _ => MailOutcome.NotFound
        };

    public async Task<bool> DiscoveryAsync(string domain, CancellationToken ct) =>
        await ScalarAsync("SELECT rystem_mail_user_discovery($1)", ct, domain) is true;

    public ValueTask DisposeAsync() => source.DisposeAsync();

    private async Task<(Guid Tenant, string Address)?> PrepareAsync(string sql, CancellationToken ct, params object[] values)
    {
        await using var command = Command(sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct);
        // A row of nulls is the database saying the user has made enough.
        return !await reader.ReadAsync(ct) ? null : reader.IsDBNull(0) ? (Guid.Empty, "") : (reader.GetGuid(0), reader.GetString(1));
    }

    private static NpgsqlParameter Json(string value) => new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = value };

    private NpgsqlCommand Command(string sql, params object[] values)
    {
        var command = source.CreateCommand(sql);
        foreach (var value in values)
            command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        return command;
    }

    private async Task<object?> ScalarAsync(string sql, CancellationToken ct, params object[] values)
    {
        await using var command = Command(sql, values);
        return await command.ExecuteScalarAsync(ct);
    }
}
