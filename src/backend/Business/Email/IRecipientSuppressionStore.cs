using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Email;

public sealed record RecipientSuppression([property:JsonIgnore] string Address,DateTimeOffset CreatedAt,Guid? ActorId,Guid Revision,bool IsHardBounce,bool CanRelease)
{
    public override string ToString() => "RecipientSuppression [redacted]";
}
public sealed record RecipientSuppressionList(DomainStatus Status,IReadOnlyList<RecipientSuppression>? Entries=null);
public interface IRecipientSuppressionStore
{
    Task<DomainStatus> AddAsync(MembershipActor actor,string? address,CancellationToken ct);
    Task<DomainStatus> ReleaseAsync(MembershipActor actor,string? address,Guid revision,string? reason,CancellationToken ct);
    Task<RecipientSuppressionList> ListAsync(MembershipActor actor,string? after,int limit,CancellationToken ct);
}
