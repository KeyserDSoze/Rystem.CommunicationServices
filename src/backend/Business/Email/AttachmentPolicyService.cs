using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

/// <summary>Reading and changing an organization's attachment policy (001-FR-019).</summary>
public sealed class AttachmentPolicyService(IAttachmentPolicyStore store)
{
    public Task<VersionedAttachmentPolicy?> ReadAsync(MembershipActor actor, CancellationToken ct) => store.ReadAsync(actor, ct);

    /// <summary>Every field is said again with each change, so that none moves unseen.</summary>
    public Task<AttachmentPolicyOutcome> SaveAsync(MembershipActor actor, string? malwareScan, int? count,
        long? perAttachment, long? total, long? expectedVersion, CancellationToken ct) =>
        AttachmentPolicy.TryCreate(malwareScan, count, perAttachment, total) is { } policy && expectedVersion >= 0
            ? store.SaveAsync(actor, policy, expectedVersion.Value, ct)
            : Task.FromResult(AttachmentPolicyOutcome.Invalid);
}
