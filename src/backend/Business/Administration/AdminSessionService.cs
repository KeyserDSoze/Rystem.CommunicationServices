using System.Security.Cryptography;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public interface IAdminSessionStore
{
    Task<bool> ReserveAttemptAsync(string bucket, CancellationToken ct);
    Task CreateAsync(byte[] digest, Administrator admin, CancellationToken ct);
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
    public async Task<AdminLoginResult> LoginAsync(string? username, string? password, CancellationToken ct)
    {
        if (!await sessions.ReserveAttemptAsync("bootstrap-login", ct))
            return new(LoginStatus.Throttled);
        var admin = await administrators.FindBootstrapAsync(ct);
        if (admin is null || password is null || password.Length is < 1 or > 128)
            return new(LoginStatus.Invalid);
        var valid = hasher.Verify(admin.PasswordHash, password);
        if (!valid || !string.Equals(username, admin.Username, StringComparison.Ordinal))
            return new(LoginStatus.Invalid);

        var random = RandomNumberGenerator.GetBytes(32);
        await sessions.CreateAsync(SHA256.HashData(random), admin, ct);
        return new(LoginStatus.Success, admin, Convert.ToHexString(random));
    }

    public Task<Administrator?> FindAsync(string? token, CancellationToken ct) =>
        Digest(token) is { } digest ? sessions.FindAsync(digest, ct) : Task.FromResult<Administrator?>(null);

    public Task RevokeAsync(string? token, CancellationToken ct) =>
        Digest(token) is { } digest ? sessions.RevokeAsync(digest, ct) : Task.CompletedTask;

    public Task<bool> ReservePasswordAttemptAsync(Guid adminId, CancellationToken ct) =>
        sessions.ReserveAttemptAsync("password:" + adminId.ToString("N"), ct);

    private static byte[]? Digest(string? token)
    {
        if (token is not { Length: 64 }) return null;
        try { return SHA256.HashData(Convert.FromHexString(token)); }
        catch (FormatException) { return null; }
    }
}
