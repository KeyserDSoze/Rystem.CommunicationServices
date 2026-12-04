namespace Rystem.CommunicationServices.Business.Administration;

public sealed class AdministratorService
{
    public AdministratorService(IAdministratorStore store, IAdministratorPasswordHasher hasher) { }
    public Task BootstrapAsync(string? initialPassword, bool allowDevelopmentDefaults, CancellationToken ct = default)
        => throw new NotImplementedException();

    public Task<bool> ChangePasswordAsync(Guid tenantId, Guid administratorId, string oldPassword,
        string newPassword, CancellationToken ct = default) => throw new NotImplementedException();
}
