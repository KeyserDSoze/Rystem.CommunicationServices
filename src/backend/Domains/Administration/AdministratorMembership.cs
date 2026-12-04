namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record AdministratorMembership(Guid TenantId, Guid Id, string Username,
    bool Enabled, bool MustChangePassword, bool IsPlatformAdministrator)
{
    public bool CanDisable(long activeCount) => !IsPlatformAdministrator && (!Enabled || activeCount > 1);
}
