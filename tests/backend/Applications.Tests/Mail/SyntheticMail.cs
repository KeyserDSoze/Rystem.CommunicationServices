using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A composed and DKIM-signed synthetic message, as the dispatcher hands it to a transport.</summary>
internal static class SyntheticMail
{
    public static OutboundEmail Create(params string[] to)
    {
        var tenant = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var fence = new ApiKeySendFence(tenant, Guid.NewGuid(), sender, Guid.NewGuid(), "sender@mail.test", "mail.test",
            0, 0, 0, null, null);
        var submission = EmailSubmission.TryCreate(sender, fence.Address, to.Length == 0 ? ["first@example.org"] : to,
            "Synthetic test", "Synthetic body", null, "test")!;
        var lease = new OutboxLease(new(tenant, Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(2), 1,
            fence, submission);
        var unsigned = new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains: true))
            .Compose(lease, DateTimeOffset.UtcNow)!;
        using var protector = new DkimKeyProtector("test-kek", RandomNumberGenerator.GetBytes(32));
        var identity = new DkimKeyIdentity(tenant, fence.DomainId, Guid.NewGuid(), fence.DomainName);
        return unsigned.WithSignedMime(new DkimMimeSigner(protector)
            .Sign(unsigned.CopyMime(), protector.Generate(identity), identity, fence.Address));
    }
}
