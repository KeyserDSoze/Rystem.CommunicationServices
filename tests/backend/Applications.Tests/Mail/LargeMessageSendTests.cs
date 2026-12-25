using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A relay that takes long over a large message: the sender already has its 250, and a send given up during
/// the data is never tried again.</summary>
public sealed class LargeMessageSendTests
{
    private const string From = "sender@mail.test", To = "first@example.org";

    [Theory]
    [InlineData(1_000, RecipientState.Uncertain)]
    [InlineData(600 * 1024, RecipientState.Accepted)]
    public async Task The_send_deadline_grows_with_the_size_of_the_message(int bytes, RecipientState expected)
    {
        await using var peer = new FakeSmtpPeer { FinalReplyDelay = TimeSpan.FromSeconds(4) };
        var transport = new MailKitEmailTransport(new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls),
            trust: peer.Trust, handoffTimeout: TimeSpan.FromSeconds(2));

        var result = await transport.DeliverAsync(new(Stored(bytes), null, [To]),
            _ => Task.FromResult<HandoffGrant?>(new(Guid.NewGuid(), [To])), CancellationToken.None);

        Assert.Equal(expected, Assert.Single(result.Recipients).State);
    }

    private static OutboundEmail Stored(int bytes)
    {
        var tenant = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var fence = new ApiKeySendFence(tenant, Guid.Empty, sender, Guid.NewGuid(), From, "mail.test", 0, 0, 0, null, null,
            Mailbox: true);
        var submission = EmailSubmission.TryCreateStored(sender, From, [To], [], [], "large", new byte[32])!;
        var envelope = OutboundEnvelope.TryCreate(new(new(tenant, Guid.NewGuid(), Guid.NewGuid()),
            DateTimeOffset.UtcNow.AddMinutes(2), 1, fence, submission), new DomainAdmissionPolicy(allowTestDomains: true))!;
        var message = new StringBuilder("DKIM-Signature: v=1; a=rsa-sha256; d=mail.test; s=s; h=from; bh=aaaa; b=bbbb\r\n")
            .Append($"From: {From}\r\nTo: {To}\r\nSubject: large\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n\r\n");
        while (message.Length < bytes) message.Append('a', 76).Append("\r\n");
        return new(envelope, Encoding.ASCII.GetBytes(message.ToString()));
    }
}
