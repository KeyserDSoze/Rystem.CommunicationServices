using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public enum OrganizationLifecycleStatus { Success = 0, Forbidden = 1, NotFound = 2, Conflict = 3 }

public interface IOrganizationLifecycleStore
{
    Task<IReadOnlyList<OrganizationStatus>> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct);
    Task<OrganizationLifecycleStatus> SetActiveAsync(MembershipActor actor, Guid target, bool active, CancellationToken ct);
}

public sealed class OrganizationLifecycleService(IOrganizationLifecycleStore store)
{
    public Task<IReadOnlyList<OrganizationStatus>> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct) =>
        store.ListAsync(actor, after, limit, ct);

    public Task<OrganizationLifecycleStatus> SetActiveAsync(MembershipActor actor, Guid target, bool active, CancellationToken ct) =>
        store.SetActiveAsync(actor, target, active, ct);
}
