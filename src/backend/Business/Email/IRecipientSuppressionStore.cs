using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Email;

public sealed record RecipientSuppression([property:JsonIgnore] string Address,DateTimeOffset CreatedAt,Guid? ActorId,Guid Revision,bool IsHardBounce,bool CanRelease,bool IsComplaint=false)
{
    public override string ToString() => "RecipientSuppression [redacted]";
}
public sealed record RecipientSuppressionList(DomainStatus Status,IReadOnlyList<RecipientSuppression>? Entries=null);
public sealed record BounceHold(Guid Revision,DateTimeOffset HeldAt,bool EvidenceComplete,int Remaining);
public sealed record BounceHoldStatus(DomainStatus Status,BounceHold? Hold=null);
public sealed record BounceHoldReconciliation(DomainStatus Status,bool Released=false,int Moved=0,int Remaining=0);

public interface IRecipientSuppressionStore
{
    Task<BounceHoldStatus> ReadHoldAsync(MembershipActor actor,CancellationToken ct);
    Task<BounceHoldReconciliation> ReconcileHoldAsync(MembershipActor actor,Guid revision,CancellationToken ct);
    Task<DomainStatus> AddAsync(MembershipActor actor,string? address,CancellationToken ct);
    Task<DomainStatus> ReleaseAsync(MembershipActor actor,string? address,Guid revision,string? reason,CancellationToken ct);
    Task<RecipientSuppressionList> ListAsync(MembershipActor actor,string? after,int limit,CancellationToken ct);
}
