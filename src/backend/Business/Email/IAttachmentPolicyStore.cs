using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

/// <summary>Version zero is an organization that stored nothing.</summary>
public sealed record VersionedAttachmentPolicy(AttachmentPolicy Policy, long Version);

public enum AttachmentPolicyOutcome { Forbidden, Done, Invalid, Conflict }

public interface IAttachmentPolicyStore
{
    /// <summary>Null when the actor may not read it.</summary>
    Task<VersionedAttachmentPolicy?> ReadAsync(MembershipActor actor, CancellationToken ct);

    Task<AttachmentPolicyOutcome> SaveAsync(MembershipActor actor, AttachmentPolicy policy, long expectedVersion,
        CancellationToken ct);
}
