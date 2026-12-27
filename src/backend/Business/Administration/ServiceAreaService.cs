using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

/// <summary>One service of an organization (014), with how much it holds.</summary>
/// <param name="IsDefault">The first service: always there, never archived.</param>
/// <param name="ApiKeys">Keys that work today.</param>
public sealed record ServiceArea(Guid Id, string Name, bool IsDefault, bool Archived, long Version, long Domains,
    long Senders, long ApiKeys, long Mailboxes);

public enum ServiceAreaStatus { Success, Invalid, Forbidden, NotFound, AlreadyExists, LimitReached, VersionConflict, Conflict }

public sealed record ServiceAreaResult(ServiceAreaStatus Status, ServiceArea? Service = null);

/// <summary>Tenant-scoped. Services are added, renamed, archived and restored; none is ever removed.</summary>
public interface IServiceAreaStore
{
    Task<IReadOnlyList<ServiceArea>> ListAsync(Guid tenantId, CancellationToken ct);
    Task<ServiceAreaResult> CreateAsync(MembershipActor actor, Guid id, string name, CancellationToken ct);
    Task<ServiceAreaResult> RenameAsync(MembershipActor actor, Guid id, string name, long version, CancellationToken ct);
    Task<ServiceAreaResult> SetArchivedAsync(MembershipActor actor, Guid id, bool archived, long version, CancellationToken ct);
}

public sealed class ServiceAreaService(IServiceAreaStore store)
{
    public Task<IReadOnlyList<ServiceArea>> ListAsync(Guid tenantId, CancellationToken ct) => store.ListAsync(tenantId, ct);

    public Task<ServiceAreaResult> CreateAsync(MembershipActor actor, string? name, CancellationToken ct) =>
        ServiceAreaName.Normalize(name) is { } normal ? store.CreateAsync(actor, Guid.NewGuid(), normal, ct) : Invalid();

    public Task<ServiceAreaResult> RenameAsync(MembershipActor actor, Guid id, string? name, long? version,
        CancellationToken ct) => ServiceAreaName.Normalize(name) is { } normal && version is >= 0
        ? store.RenameAsync(actor, id, normal, version.Value, ct) : Invalid();

    public Task<ServiceAreaResult> SetArchivedAsync(MembershipActor actor, Guid id, bool archived, long? version,
        CancellationToken ct) => version is >= 0 ? store.SetArchivedAsync(actor, id, archived, version.Value, ct) : Invalid();

    private static Task<ServiceAreaResult> Invalid() => Task.FromResult(new ServiceAreaResult(ServiceAreaStatus.Invalid));
}
