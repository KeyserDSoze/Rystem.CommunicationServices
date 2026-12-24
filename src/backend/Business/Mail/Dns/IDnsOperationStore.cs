using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <summary>Why a plan is shown but cannot be applied.</summary>
public enum DnsPlanBlock { NameServersMismatch, NameServersUnverified, Delegated }

public enum DnsOperationState { Pending, Applying, Applied, PartiallyApplied, Conflict, Failed, Uncertain, Cancelled }

public enum DnsChangeState { Applied, Conflict, Failed, Uncertain, Cancelled }

/// <param name="Current">Only the values of the zone that concern this record.</param>
/// <param name="Fingerprint">Of the record set the change was computed from.</param>
public sealed record DnsPlannedChange(Guid Id, DnsPurpose Purpose, string Name, DnsRecordType Type, DnsChangeKind Kind, int Ttl,
    IReadOnlyList<string> Add, IReadOnlyList<string> Remove, IReadOnlyList<string> Current, bool RequiresApproval,
    DnsRecordReason Reason, string Fingerprint, IReadOnlyList<string>? Owned = null)
{
    public bool Writes => Kind is DnsChangeKind.Create or DnsChangeKind.AddValue or DnsChangeKind.Replace or DnsChangeKind.Remove;
}

public sealed record DnsPlan(Guid TenantId, Guid Id, Guid DomainId, Guid ConnectionId, IReadOnlyList<DnsPlannedChange> Changes,
    DnsPlanBlock? Blocked, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, Guid? RollbackOf = null);

/// <param name="Added">The values confirmed by reading the zone again, or asked for when not confirmed.</param>
public sealed record DnsChangeOutcome(Guid ChangeId, string Name, DnsRecordType Type, DnsChangeState State,
    IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string>? Owned = null,
    IReadOnlyList<string>? Released = null);

public sealed record DnsOperation(Guid Id, Guid PlanId, Guid DomainId, Guid ConnectionId, DnsOperationState State,
    IReadOnlyList<DnsChangeOutcome> Results, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, Guid? RollbackOf = null);

public enum DnsSubmitStatus { Accepted, Existing, Forbidden, NotFound, Expired }

/// <summary>Plans and operations as an organization sees them.</summary>
public interface IDnsOperationStore
{
    Task<IReadOnlyList<DnsOwnedValue>> ReadOwnedAsync(Guid tenantId, Guid domainId, string zoneResource, CancellationToken ct);
    /// <summary>An operation with the changes of its plan that were submitted.</summary>
    Task<(DomainStatus Status, DnsOperation? Operation, IReadOnlyList<DnsPlannedChange>? Changes)> ReadOperationAsync(
        MembershipActor actor, Guid domainId, Guid operationId, CancellationToken ct);
    /// <summary>Saves a preview. It expires ten minutes later.</summary>
    Task<(DomainStatus Status, DnsPlan? Plan)> SavePlanAsync(MembershipActor actor, Guid domainId, Guid connectionId,
        IReadOnlyList<DnsPlannedChange> changes, DnsPlanBlock? blocked, Guid? rollbackOf, CancellationToken ct);
    Task<(DomainStatus Status, DnsPlan? Plan, DnsOperation? Operation)> ReadPlanAsync(MembershipActor actor, Guid domainId,
        Guid planId, CancellationToken ct);
    /// <summary>One operation per plan: a second submission returns the first.</summary>
    Task<(DnsSubmitStatus Status, DnsOperation? Operation)> SubmitAsync(MembershipActor actor, Guid domainId, Guid planId,
        IReadOnlyList<Guid> changeIds, CancellationToken ct);
    Task<(DomainStatus Status, IReadOnlyList<DnsOperation>? Operations)> ListAsync(MembershipActor actor, Guid domainId,
        CancellationToken ct);
}

/// <summary>An operation a worker holds for a limited time.</summary>
/// <param name="Recovering">A previous worker stopped after it may have written: nothing is written again.</param>
public sealed record DnsOperationClaim(Guid TenantId, Guid OperationId, Guid LeaseId, bool Recovering, string DomainName,
    bool DomainEnabled, bool DomainVerified, DnsStoredConnection Connection, bool ZoneAssigned,
    IReadOnlyList<DnsPlannedChange> Changes);

public interface IDnsOperationQueue
{
    Task<DnsOperationClaim?> ClaimAsync(CancellationToken ct);
    /// <summary>Saves the outcome and records as owned only confirmed values.</summary>
    Task<bool> CompleteAsync(DnsOperationClaim claim, DnsOperationState state, IReadOnlyList<DnsChangeOutcome> results,
        CancellationToken ct);
}
