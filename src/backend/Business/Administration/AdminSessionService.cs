using System.Net;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public interface IAdminSessionStore
{
    Task<bool> ReserveAttemptAsync(string bucket, CancellationToken ct);
    /// <summary>secondFactor records that this sign-in proved a code.</summary>
    Task<bool> CreateAsync(byte[] digest, Administrator admin, bool secondFactor, CancellationToken ct);
    Task<AdminSession?> FindAsync(byte[] digest, CancellationToken ct);
    Task RevokeAsync(byte[] digest, CancellationToken ct);
    /// <summary>The one digest of the list that names a current known browser of this account.</summary>
    Task<byte[]?> FindDeviceAsync(Guid tenantId, Guid administratorId, byte[][] digests, CancellationToken ct);
    Task<bool> RememberDeviceAsync(byte[] digest, byte[]? replaced, Administrator admin, CancellationToken ct);
}

public sealed record AdminSession(Administrator Administrator, bool SecondFactorVerified)
{
    public override string ToString() => "AdminSession";
}

public enum LoginStatus { Success, Invalid, Throttled, MfaRequired, MfaInvalid }
public sealed record AdminLoginResult(LoginStatus Status, Administrator? Administrator = null, string? Token = null,
    string? KnownBrowser = null, bool SecondFactorVerified = false)
{
    public override string ToString() => Status.ToString();
}

public sealed class AdminSessionService(IAdministratorStore administrators, IAdminSessionStore sessions,
    IAdministratorPasswordHasher hasher, MfaService mfa, SecondFactorPolicy policy)
{
    // A browser holds one token for each account that signed in from it, newest first.
    private const int MaxAccountsPerBrowser = 5;
    private readonly Lazy<string> dummyHash = new(() => hasher.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));

    public async Task<AdminLoginResult> LoginAsync(string? username, string? password, CancellationToken ct, Guid? tenantId = null,
        IPAddress? client = null, string? knownBrowser = null, string? code = null)
    {
        // Without a tenant ID only the bootstrap account can be meant; any other name is unknown.
        var admin = tenantId is null ? await administrators.FindBootstrapAsync(ct) :
            username is { Length: >= 1 and <= 64 } ? await administrators.FindByUsernameAsync(tenantId.Value, username, ct) : null;
        if (!string.Equals(username, admin?.Username, StringComparison.Ordinal)) admin = null;

        var (tokens, known) = await KnownBrowserAsync(knownBrowser, admin, ct);
        foreach (var bucket in LoginThrottlePolicy.Buckets(client, admin?.Id, tenantId, username, known?.Digest))
            if (!await sessions.ReserveAttemptAsync(bucket, ct))
                return new(LoginStatus.Throttled);
        if (password is null || password.Length is < 1 or > 128)
            return new(LoginStatus.Invalid);
        if (admin is null)
        {
            // Avoid a cheap credential-enumeration path for unknown accounts.
            _ = hasher.Verify(dummyHash.Value, password);
            return new(LoginStatus.Invalid);
        }
        if (!hasher.Verify(admin.PasswordHash, password))
            return new(LoginStatus.Invalid);

        // Only now, with the password proved, may the answer depend on the second factor.
        var factor = await mfa.FindAsync(admin.TenantId, admin.Id, ct);
        var verified = false;
        if (factor?.Secret is not null)
        {
            if (string.IsNullOrEmpty(code)) return new(LoginStatus.MfaRequired);
            // Guesses from unknown browsers share a limit per account; a known browser keeps its own.
            if (known is null && (factor.Blocked || !await sessions.ReserveAttemptAsync("code:" + admin.Id.ToString("N"), ct)))
                return new(LoginStatus.Throttled);
            if (!await mfa.VerifyAsync(admin, factor, code, ct)) return new(LoginStatus.MfaInvalid);
            verified = true;
        }

        return await StartSessionAsync(admin, verified, tokens, known, ct);
    }

    /// <summary>Signs in an account whose identity Microsoft Entra ID has proved. A second factor required there
    /// counts; otherwise the account's own is asked, as after a password.</summary>
    public async Task<AdminLoginResult> LoginProvedAsync(Administrator admin, bool secondFactorProved, IPAddress? client,
        string? knownBrowser, string? code, CancellationToken ct)
    {
        var (tokens, known) = await KnownBrowserAsync(knownBrowser, admin, ct);
        var verified = secondFactorProved;
        if (!verified && await mfa.FindAsync(admin.TenantId, admin.Id, ct) is { Secret: not null } factor)
        {
            if (string.IsNullOrEmpty(code)) return new(LoginStatus.MfaRequired);
            foreach (var bucket in LoginThrottlePolicy.Buckets(client, admin.Id, admin.TenantId, admin.Username, known?.Digest))
                if (!await sessions.ReserveAttemptAsync(bucket, ct))
                    return new(LoginStatus.Throttled);
            if (known is null && (factor.Blocked || !await sessions.ReserveAttemptAsync("code:" + admin.Id.ToString("N"), ct)))
                return new(LoginStatus.Throttled);
            if (!await mfa.VerifyAsync(admin, factor, code, ct)) return new(LoginStatus.MfaInvalid);
            verified = true;
        }
        return await StartSessionAsync(admin, verified, tokens, known, ct);
    }

    private async Task<AdminLoginResult> StartSessionAsync(Administrator admin, bool verified, IReadOnlyList<Token> tokens,
        Token? known, CancellationToken ct)
    {
        var random = RandomNumberGenerator.GetBytes(32);
        if (!await sessions.CreateAsync(SHA256.HashData(random), admin, verified, ct))
            return new(LoginStatus.Invalid);
        // A password alone does not make a browser known while a second factor is still missing.
        return new(LoginStatus.Success, admin, Convert.ToHexString(random),
            verified || !policy.Required ? await RememberAsync(admin, tokens, known, ct) : null, verified);
    }

    /// <summary>Makes this browser known for an account that has just proved its password.
    /// Returns the new cookie value, or null when the account changed meanwhile.</summary>
    public async Task<string?> RememberBrowserAsync(Administrator admin, string? knownBrowser, CancellationToken ct)
    {
        var (tokens, known) = await KnownBrowserAsync(knownBrowser, admin, ct);
        return await RememberAsync(admin, tokens, known, ct);
    }

    public Task<AdminSession?> FindAsync(string? token, CancellationToken ct) =>
        Digest(token) is { } digest ? sessions.FindAsync(digest, ct) : Task.FromResult<AdminSession?>(null);

    public Task RevokeAsync(string? token, CancellationToken ct) =>
        Digest(token) is { } digest ? sessions.RevokeAsync(digest, ct) : Task.CompletedTask;

    /// <summary>One sign-in attempt of a client, counted with its password attempts.</summary>
    public Task<bool> ReserveSourceAttemptAsync(IPAddress? client, CancellationToken ct) =>
        sessions.ReserveAttemptAsync("source-login:" + LoginThrottlePolicy.Client(client), ct);

    public Task<bool> ReservePasswordAttemptAsync(Guid adminId, CancellationToken ct) =>
        sessions.ReserveAttemptAsync("password:" + adminId.ToString("N"), ct);

    private sealed record Token(string Value, byte[] Digest);

    private async Task<(IReadOnlyList<Token> Tokens, Token? Known)> KnownBrowserAsync(string? cookie, Administrator? admin,
        CancellationToken ct)
    {
        var values = cookie is { Length: <= MaxAccountsPerBrowser * 65 } ? cookie.Split('.') : [];
        var tokens = values.Take(MaxAccountsPerBrowser)
            .Select(value => Digest(value) is { } digest ? new Token(value, digest) : null)
            .OfType<Token>().ToList();
        if (tokens.Count == 0) return (tokens, null);
        // Unknown names are looked up too, so a cookie does not change how long they take.
        var found = await sessions.FindDeviceAsync(admin?.TenantId ?? Guid.Empty, admin?.Id ?? Guid.Empty,
            tokens.Select(x => x.Digest).ToArray(), ct);
        return (tokens, found is null ? null : tokens.Find(x => x.Digest.AsSpan().SequenceEqual(found)));
    }

    private async Task<string?> RememberAsync(Administrator admin, IReadOnlyList<Token> tokens, Token? known, CancellationToken ct)
    {
        var random = RandomNumberGenerator.GetBytes(32);
        if (!await sessions.RememberDeviceAsync(SHA256.HashData(random), known?.Digest, admin, ct)) return null;
        return string.Join('.', tokens.Where(x => x != known).Select(x => x.Value)
            .Prepend(Convert.ToHexString(random)).Take(MaxAccountsPerBrowser));
    }

    private static byte[]? Digest(string? token)
    {
        if (token is not { Length: 64 }) return null;
        try { return SHA256.HashData(Convert.FromHexString(token)); }
        catch (FormatException) { return null; }
    }
}
