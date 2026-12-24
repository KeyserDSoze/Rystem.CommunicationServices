using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class MimeKitEmailComposerTests
{
    private static readonly DateTimeOffset ServerDate=new(2026,12,8,10,20,30,TimeSpan.FromHours(1));

    private static OutboxLease Lease(string? body="First line\nSecond line è",string? htmlBody=null)
    {
        var tenant=Guid.NewGuid();
        var sender=Guid.NewGuid();
        var fence=new ApiKeySendFence(tenant,Guid.NewGuid(),sender,Guid.NewGuid(),"Sales@mail.test",
            "mail.test",0,0,0,null,null);
        var submission=EmailSubmission.TryCreate(sender,fence.Address,["A@example.org","b@example.net"],"Caffè",
            body,htmlBody,"private-key")!;
        return new(new(tenant,Guid.NewGuid(),Guid.NewGuid()),ServerDate.AddMinutes(2),1,fence,submission);
    }

    [Fact]
    public void Composes_only_canonical_headers_and_plain_text_with_stable_message_id()
    {
        var lease=Lease();
        var composer=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true));
        var composed=composer.Compose(lease,ServerDate)!;
        Assert.Equal(lease.Reference.MessageId,composed.Envelope.MessageId);
        Assert.Equal(lease.Submission.From,composed.Envelope.From);
        Assert.Equal(lease.Submission.Recipients,composed.Envelope.Recipients);
        var bytes=composed.CopyMime();
        Assert.InRange(bytes.Length,1,OutboundEmail.MaximumMimeBytes);
        Assert.All(bytes,b=>Assert.InRange((int)b,0,127));
        var wire=Encoding.ASCII.GetString(bytes);
        Assert.DoesNotContain("\n",wire.Replace("\r\n","",StringComparison.Ordinal));
        using var message=MimeMessage.Load(new MemoryStream(bytes));
        Assert.Equal(lease.Submission.From,Assert.Single(message.From.Mailboxes).Address);
        Assert.Equal(lease.Submission.Recipients,message.To.Mailboxes.Select(x=>x.Address).ToArray());
        Assert.Empty(message.Cc);
        Assert.Empty(message.Bcc);
        Assert.Null(message.Sender);
        Assert.Equal(lease.Submission.Subject,message.Subject);
        Assert.Equal(ServerDate.ToUniversalTime(),message.Date);
        Assert.Equal(lease.Reference.MessageId.ToString("N")+"@mail.test",message.MessageId);
        Assert.Equal(lease.Submission.TextBody,message.TextBody!.Replace("\r\n","\n",StringComparison.Ordinal).TrimEnd('\n'));
        Assert.IsType<TextPart>(message.Body);
        Assert.DoesNotContain(message.Headers,h=>h.Field.Equals("DKIM-Signature",StringComparison.OrdinalIgnoreCase) ||
            h.Field.Equals("Return-Path",StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("private-key",wire,StringComparison.Ordinal);
        var second=composer.Compose(lease with {AttemptCount=2},ServerDate.AddMinutes(1))!;
        Assert.Equal(composed.Envelope.InternetMessageId,second.Envelope.InternetMessageId);
        Assert.Equal(bytes,composer.Compose(lease,ServerDate)!.CopyMime());
    }

    [Fact]
    public void Denies_invalid_lease_or_mismatched_sender_and_domain()
    {
        var lease=Lease();
        var composer=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true));
        Assert.Null(composer.Compose(lease with {Reference=lease.Reference with {TenantId=Guid.NewGuid()}},ServerDate));
        Assert.Null(composer.Compose(lease with {Reference=lease.Reference with {MessageId=Guid.Empty}},ServerDate));
        Assert.Null(composer.Compose(lease with {Reference=lease.Reference with {LeaseId=Guid.Empty}},ServerDate));
        Assert.Null(composer.Compose(lease with {AttemptCount=0},ServerDate));
        Assert.Null(composer.Compose(lease with {Fence=lease.Fence with {Address="Other@mail.test"}},ServerDate));
        Assert.Null(composer.Compose(lease with {Fence=lease.Fence with {SenderId=Guid.NewGuid()}},ServerDate));
        Assert.Null(composer.Compose(lease with {Fence=lease.Fence with {DomainName="other.example.net"}},ServerDate));
        Assert.Null(composer.Compose(lease,default));
        Assert.Null(new MimeKitEmailComposer(new DomainAdmissionPolicy()).Compose(lease,ServerDate));
    }

    [Fact]
    public void Composes_html_and_plain_alternatives_and_supports_html_only_messages()
    {
        var composer=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true));
        var combined=Lease("Plain fallback","<p>HTML &amp; details</p>");
        var combinedEmail=composer.Compose(combined,ServerDate)!;
        using var combinedMessage=MimeMessage.Load(new MemoryStream(combinedEmail.CopyMime()));
        var alternative=Assert.IsType<MultipartAlternative>(combinedMessage.Body);
        Assert.Collection(alternative,
            part=>Assert.Equal("plain",Assert.IsType<TextPart>(part).ContentType.MediaSubtype),
            part=>Assert.Equal("html",Assert.IsType<TextPart>(part).ContentType.MediaSubtype));
        Assert.Equal(combined.Submission.TextBody,combinedMessage.TextBody!.TrimEnd('\r','\n'));
        Assert.Contains("HTML &amp; details",combinedMessage.HtmlBody,StringComparison.Ordinal);

        var htmlOnly=Lease(null,"<p>HTML only</p>");
        var htmlOnlyEmail=composer.Compose(htmlOnly,ServerDate)!;
        using var htmlOnlyMessage=MimeMessage.Load(new MemoryStream(htmlOnlyEmail.CopyMime()));
        Assert.IsType<TextPart>(htmlOnlyMessage.Body);
        Assert.Equal("html",Assert.IsType<TextPart>(htmlOnlyMessage.Body).ContentType.MediaSubtype);
        Assert.Contains("HTML only",htmlOnlyMessage.HtmlBody,StringComparison.Ordinal);
    }

    private static OutboxLease Addressed(string[]? cc=null,string[]? bcc=null,string[]? replyTo=null)
    {
        var lease=Lease();
        var submission=EmailSubmission.TryCreate(lease.Fence.SenderId,lease.Fence.Address,lease.Submission.Recipients,"Caffè",
            "Synthetic body","<p>Synthetic body</p>","private-key",cc,bcc,replyTo)!;
        return lease with {Submission=submission};
    }

    [Fact]
    public void Composes_cc_and_reply_to_headers_and_never_writes_bcc()
    {
        var lease=Addressed(["c@example.org","d@example.net"],["hidden@example.net","secret@example.org"],["replies@example.net"]);
        var composed=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true)).Compose(lease,ServerDate)!;
        Assert.Equal(lease.Submission.Recipients,composed.Envelope.To);
        Assert.Equal(lease.Submission.Cc,composed.Envelope.Cc);
        Assert.Equal(lease.Submission.ReplyTo,composed.Envelope.ReplyTo);
        Assert.Equal(new[]{"A@example.org","b@example.net","c@example.org","d@example.net","hidden@example.net","secret@example.org"},
            composed.Envelope.Recipients);
        var bytes=composed.CopyMime();
        using var message=MimeMessage.Load(new MemoryStream(bytes));
        Assert.Equal(lease.Submission.Recipients,message.To.Mailboxes.Select(x=>x.Address).ToArray());
        Assert.Equal(lease.Submission.Cc,message.Cc.Mailboxes.Select(x=>x.Address).ToArray());
        Assert.Equal(lease.Submission.ReplyTo,message.ReplyTo.Mailboxes.Select(x=>x.Address).ToArray());
        Assert.Empty(message.Bcc);
        var wire=Encoding.ASCII.GetString(bytes);
        foreach(var hidden in new[]{"Bcc","hidden","secret"})
            Assert.DoesNotContain(hidden,wire,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Envelopes_match_only_with_identical_address_roles()
    {
        var composer=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true));
        var lease=Addressed(cc:["x@example.net"],bcc:["y@example.net"]);
        var envelope=composer.Compose(lease,ServerDate)!.Envelope;
        Assert.True(envelope.Matches(composer.Compose(lease,ServerDate)!.Envelope));
        OutboundEnvelope Other(string[]? cc,string[]? bcc,string[]? replyTo=null)
            => composer.Compose(lease with {Submission=EmailSubmission.TryCreate(lease.Fence.SenderId,lease.Fence.Address,
                lease.Submission.Recipients,"Caffè","Synthetic body",null,"private-key",cc,bcc,replyTo)!},ServerDate)!.Envelope;
        Assert.False(envelope.Matches(Other(["x@example.net","y@example.net"],null)));
        Assert.False(envelope.Matches(Other(null,["x@example.net","y@example.net"])));
        Assert.False(envelope.Matches(Other(["x@example.net"],["y@example.net"],["r@example.net"])));
    }

    [Fact]
    public void Bounded_payload_is_immutable_redacted_and_compatible_with_dkim_signer()
    {
        var lease=Lease(new string('è',16384));
        var composed=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true)).Compose(lease,ServerDate)!;
        var original=composed.CopyMime();
        var copy=composed.CopyMime();
        Array.Clear(copy);
        Assert.Equal(original,composed.CopyMime());
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=new DkimKeyIdentity(lease.Fence.TenantId,lease.Fence.DomainId,Guid.NewGuid(),lease.Fence.DomainName);
        var signed=new DkimMimeSigner(protector).Sign(original,protector.Generate(identity),identity,lease.Submission.From);
        var handoff=composed.WithSignedMime(signed);
        Assert.Same(composed.Envelope,handoff.Envelope);
        Assert.Contains("DKIM-Signature:",Encoding.ASCII.GetString(handoff.CopyMime()),StringComparison.OrdinalIgnoreCase);
        using var parsed=MimeMessage.Load(new MemoryStream(handoff.CopyMime()));
        Assert.Equal(composed.Envelope.InternetMessageId,parsed.MessageId);
        Assert.Equal(lease.Submission.Recipients,parsed.To.Mailboxes.Select(x=>x.Address).ToArray());
        Assert.Equal(lease.Submission.TextBody,parsed.TextBody!.TrimEnd('\r','\n'));
        Assert.Throws<ArgumentException>(()=>composed.WithSignedMime([]));
        Assert.Throws<ArgumentException>(()=>composed.WithSignedMime(new byte[OutboundEmail.MaximumMimeBytes+1]));
        foreach(var text in new[] {JsonSerializer.Serialize(handoff),JsonSerializer.Serialize(handoff.Envelope),handoff.ToString(),handoff.Envelope.ToString()})
        {
            Assert.DoesNotContain(lease.Submission.From,text,StringComparison.Ordinal);
            Assert.DoesNotContain("A@example.org",text,StringComparison.Ordinal);
            Assert.DoesNotContain("private-key",text,StringComparison.Ordinal);
        }
    }
}
