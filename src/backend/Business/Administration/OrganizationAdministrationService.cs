using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public interface IOrganizationAdministrationStore
{
    Task<IReadOnlyList<AdministrationAuditEvent>> ListAuditAsync(Guid tenantId, int limit, CancellationToken ct);
    Task<bool> RenameAsync(MembershipActor actor, string name, CancellationToken ct);
}

public enum RenameStatus { Success, Invalid, Forbidden }

public sealed class OrganizationAdministrationService(IOrganizationAdministrationStore store)
{
    public Task<IReadOnlyList<AdministrationAuditEvent>> ListAuditAsync(Guid tenantId, int limit, CancellationToken ct) =>
        store.ListAuditAsync(tenantId, limit, ct);

    public async Task<RenameStatus> RenameAsync(MembershipActor actor, string? name, CancellationToken ct)
    {
        name = name?.Trim();
        if (!Organization.IsValidName(name)) return RenameStatus.Invalid;
        return await store.RenameAsync(actor, name!, ct) ? RenameStatus.Success : RenameStatus.Forbidden;
    }
}
