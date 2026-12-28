using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class AttachmentPolicyTests
{
    [Fact]
    public void An_organization_without_a_policy_has_the_platform_maximums_and_requires_scanning()
    {
        var policy = AttachmentPolicy.Default;
        Assert.Equal((MalwareScan.Required, 20, 52_428_800L, 52_428_800L),
            (policy.MalwareScan, policy.MaxAttachmentsPerMessage, policy.MaxBytesPerAttachment, policy.MaxTotalBytesPerMessage));
        Assert.True(policy.AttachmentsEnabled);
    }

    [Fact]
    public void A_policy_only_lowers_the_platform_ceilings()
    {
        Assert.Equal(MalwareScan.Off, AttachmentPolicy.TryCreate("off", 1, 1, 1)!.MalwareScan);
        Assert.False(AttachmentPolicy.TryCreate("required", 0, 1, 1)!.AttachmentsEnabled);
        Assert.NotNull(AttachmentPolicy.TryCreate("required", 20, 52_428_800, 52_428_800));
        foreach (var policy in new[]
        {
            AttachmentPolicy.TryCreate("required", 21, 1, 1), AttachmentPolicy.TryCreate("required", -1, 1, 1),
            AttachmentPolicy.TryCreate("required", 1, 0, 1), AttachmentPolicy.TryCreate("required", 1, 1, 0),
            AttachmentPolicy.TryCreate("required", 1, 52_428_801, 52_428_801),
            AttachmentPolicy.TryCreate("required", 1, 1, 52_428_801), AttachmentPolicy.TryCreate("required", 1, 2, 1),
            AttachmentPolicy.TryCreate("Required", 1, 1, 1), AttachmentPolicy.TryCreate("maybe", 1, 1, 1),
            AttachmentPolicy.TryCreate(null, 1, 1, 1), AttachmentPolicy.TryCreate("off", null, 1, 1),
            AttachmentPolicy.TryCreate("off", 1, null, 1), AttachmentPolicy.TryCreate("off", 1, 1, null)
        })
            Assert.Null(policy);
    }
}
