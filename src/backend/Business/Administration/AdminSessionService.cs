using System.Security.Cryptography;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public interface IAdminSessionStore
{
    Task<bool> ReserveAttemptAsync(string bucket, CancellationToken ct);
    Task<bool> CreateAsync(byte[] digest, Administrator admin, CancellationToken ct);
    Task<Administrator?> FindAsync(byte[] digest, CancellationToken ct);
    Task RevokeAsync(byte[] digest, CancellationToken ct);
}

public enum LoginStatus { Success, Invalid, Throttled }
public sealed record AdminLoginResult(LoginStatus Status, Administrator? Administrator = null, string? Token = null)
{
    public override string ToString() => Status.ToString();
}

public sealed class AdminSessionService(IAdministratorStore administrators, IAdminSessionStore sessions,
    IAdministratorPasswordHasher hasher)
{
    private readonly Lazy<string> dummyHash = new(() => hasher.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));

    public async Task<AdminLoginResult> LoginAsync(string? username, string? password, CancellationToken ct, Guid? tenantId = null)
    {
        // Explicit tenant login is scoped to an existing account; unknown IDs share one bucket.
        // The bootstrap account keeps the same bucket even when its tenant ID is supplied.
        var admin = tenantId is null ? await administrators.FindBootstrapAsync(ct) :
            username is { Length: >= 1 and <= 64 } ? await administrators.FindByUsernameAsync(tenantId.Value, username, ct) : null;
        var bucket = tenantId is null || admin?.IsBootstrap == true ? "bootstrap-login" :
            admin is null ? "unknown-tenant-login" : "tenant-login:" + admin.TenantId.ToString("N") + ":" + admin.Id.ToString("N");
        if (!await sessions.ReserveAttemptAsync(bucket, ct))
            return new(LoginStatus.Throttled);
        if (password is null || password.Length is < 1 or > 128)
            return new(LoginStatus.Invalid);
        if (admin is null)
        {
            // Avoid a cheap credential-enumeration path for unknown tenant accounts.
            _ = hasher.Verify(dummyHash.Value, password);
            return new(LoginStatus.Invalid);
        }
        var valid = hasher.Verify(admin.PasswordHash, password);
        if (!valid || !string.Equals(username, admin.Username, StringComparison.Ordinal))
            return new(LoginStatus.Invalid);

        var random = RandomNumberGenerator.GetBytes(32);
        if (!await sessions.CreateAsync(SHA256.HashData(random), admin, ct))
            return new(LoginStatus.Invalid);
        return new(LoginStatus.Success, admin, Convert.ToHexString(random));
    }

    public Task<Administrator?> FindAsync(string? token, CancellationToken ct) =>
        Digest(token) is { } digest ? sessions.FindAsync(digest, ct) : Task.FromResult<Administrator?>(null);

    public Task RevokeAsync(string? token, CancellationToken ct) =>
        Digest(token) is { } digest ? sessions.RevokeAsync(digest, ct) : Task.CompletedTask;

    public Task<bool> ReserveSourceAttemptAsync(string source, CancellationToken ct) =>
        sessions.ReserveAttemptAsync("source-login:" +
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source))), ct);

    public Task<bool> ReservePasswordAttemptAsync(Guid adminId, CancellationToken ct) =>
        sessions.ReserveAttemptAsync("password:" + adminId.ToString("N"), ct);

    private static byte[]? Digest(string? token)
    {
        if (token is not { Length: 64 }) return null;
        try { return SHA256.HashData(Convert.FromHexString(token)); }
        catch (FormatException) { return null; }
    }
}
