using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class MailpitAcceptanceTests
{
    [Fact]
    public async Task Signed_message_is_captured_by_mailpit_over_mandatory_tls()
    {
        if(Environment.GetEnvironmentVariable("MAILPIT_LAB_HOST") is not { } host) return;
        // Fixed private laboratory destination only; never use an external SMTP host.
        Assert.Equal("172.30.235.10",host);
        var directory=Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR")
            ?? throw new InvalidOperationException("Postfix fixture directory is required.");
        var tenant=Guid.NewGuid();
        var sender=Guid.NewGuid();
        var fence=new ApiKeySendFence(tenant,Guid.NewGuid(),sender,Guid.NewGuid(),"sender@mail.test",
            "mail.test",0,0,0,null,null);
        var submission=EmailSubmission.TryCreate(sender,fence.Address,["first@lab.test","second@lab.test"],
            "Synthetic Mailpit acceptance","Synthetic body\nSecond line è","mailpit-test")!;
        var lease=new OutboxLease(new(tenant,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission);
        var unsigned=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true)).Compose(lease,DateTimeOffset.UtcNow);
        Assert.NotNull(unsigned);
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=new DkimKeyIdentity(tenant,fence.DomainId,Guid.NewGuid(),fence.DomainName);
        var key=protector.Generate(identity);
        var signed=unsigned.WithSignedMime(new DkimMimeSigner(protector).Sign(unsigned.CopyMime(),key,identity,fence.Address));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var transport=new MailKitEmailTransport(new(host,1025,SmtpRelayTls.StartTls));
        var result=await transport.DeliverAsync(new(signed,null,signed.Envelope.Recipients),
            _=>Task.FromResult<HandoffGrant?>(new(Guid.NewGuid(),signed.Envelope.Recipients)),timeout.Token);
        Assert.True(result.HandedOff);
        Assert.All(result.Recipients,x=>Assert.Equal(RecipientState.Accepted,x.State));
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory,"mailpit.eml"),signed.CopyMime(),timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(directory,"mailpit.owner"),identity.TxtName,timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(directory,"mailpit.txt"),key.PublicKey.TxtValue,timeout.Token);
    }
}
