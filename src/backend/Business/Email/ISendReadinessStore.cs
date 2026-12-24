using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Email;

public sealed record ReadinessSender(Guid Id, string Address);

/// <summary>Current state and evidence of one organization; times are compared with the database clock.</summary>
public sealed record SendReadinessFacts(DateTimeOffset CheckedAt, bool DomainRegistered, bool DomainVerified, bool ProofLapsed,
    DateTimeOffset? ProofUntil, bool DkimReady, DateTimeOffset? DkimUntil, ReadinessSender? ReadySender,
    ReadinessSender? GrantedSender, int Unfinished, DateTimeOffset? OldestUnfinished, bool BounceHold, bool PayloadOverdue, bool RecentlySent);

public interface ISendReadinessStore
{
    /// <summary>Null when the actor is no longer a current administrator of the organization.</summary>
    Task<SendReadinessFacts?> ReadAsync(MembershipActor actor, CancellationToken ct);
}
