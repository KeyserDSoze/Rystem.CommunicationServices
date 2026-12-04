using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public sealed class AdministratorService(IAdministratorStore store, IAdministratorPasswordHasher hasher)
{
    public async Task BootstrapAsync(string? initialPassword, bool allowDevelopmentDefaults, CancellationToken ct = default)
    {
        if (await store.FindBootstrapAsync(ct) is not null)
            return;

        var password = initialPassword ?? (allowDevelopmentDefaults ? "admin" : null);
        var isDevelopmentDefault = allowDevelopmentDefaults && password == "admin";
        if (password is null || password.Length > 128 ||
            (!isDevelopmentDefault && (password.Length < 20 || string.IsNullOrWhiteSpace(password))))
            throw new ArgumentException("A unique initial password of 20 to 128 characters is required.");

        var administrator = new Administrator(Guid.NewGuid(), Guid.NewGuid(), "admin",
            hasher.Hash(password), true, 0);
        await store.TryBootstrapAsync(administrator, ct);
    }

    public async Task<bool> ChangePasswordAsync(Guid tenantId, Guid administratorId, string oldPassword,
        string newPassword, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || administratorId == Guid.Empty ||
            string.IsNullOrEmpty(oldPassword) || oldPassword.Length > 128 ||
            !Administrator.IsAcceptableReplacement(newPassword) ||
            string.Equals(oldPassword, newPassword, StringComparison.Ordinal))
            return false;

        var administrator = await store.FindAsync(tenantId, administratorId, ct);
        if (administrator is null || !hasher.Verify(administrator.PasswordHash, oldPassword))
            return false;

        return await store.TryReplacePasswordAsync(tenantId, administratorId, administrator.Version,
            hasher.Hash(newPassword), ct);
    }
}
