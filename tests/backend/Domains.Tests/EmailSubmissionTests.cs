using System.Text.Json;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class EmailSubmissionTests
{
    private static readonly Guid Sender = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    [Fact]
    public void Normalizes_mailboxes_and_line_endings_with_stable_versioned_fingerprint()
    {
        var message = EmailSubmission.TryCreate(Sender,"Sales@EXAMPLE.COM",["A@EXAMPLE.NET","b@example.org"],
            "Hello","One\r\nTwo","request-1")!;
        Assert.Equal("Sales@example.com",message.From);
        Assert.Equal(new[] {"A@example.net","b@example.org"},message.Recipients);
        Assert.Equal("One\nTwo",message.TextBody);
        Assert.Equal("354ebfe6815a2186abe1eff0d9c128cb7bc2f5f9019e67f3b0693b740d82697c",
            Convert.ToHexStringLower(message.CopyFingerprint()));
        var equivalent = EmailSubmission.TryCreate(Sender,"Sales@example.com",["A@example.net","b@example.org"],
            "Hello","One\nTwo","another-key")!;
        Assert.Equal(message.CopyFingerprint(),equivalent.CopyFingerprint());
        var changed = new[] {
            EmailSubmission.TryCreate(Guid.NewGuid(),message.From,message.Recipients,message.Subject,message.TextBody,"request-1"),
            EmailSubmission.TryCreate(Sender,"sales@example.com",message.Recipients,message.Subject,message.TextBody,"request-1"),
            EmailSubmission.TryCreate(Sender,message.From,["b@example.org","A@example.net"],message.Subject,message.TextBody,"request-1"),
            EmailSubmission.TryCreate(Sender,message.From,["a@example.net","b@example.org"],message.Subject,message.TextBody,"request-1"),
            EmailSubmission.TryCreate(Sender,message.From,message.Recipients,"Other",message.TextBody,"request-1"),
            EmailSubmission.TryCreate(Sender,message.From,message.Recipients,message.Subject,"One\nTwo!","request-1")
        };
        Assert.All(changed,value=>Assert.NotEqual(message.CopyFingerprint(),value!.CopyFingerprint()));
    }

    [Fact]
    public void Rejects_unsafe_mailboxes_duplicates_headers_and_invalid_unicode()
    {
        Assert.Null(EmailSubmission.TryCreate(Guid.Empty,"a@example.com",["b@example.net"],"Hello","Body","key"));
        foreach (var address in new string?[] { null,"","Name <a@example.com>","a@example.com,b@example.net","a@example.com\r\nBcc:x@example.net","a@localhost","a..b@example.com" })
        {
            Assert.Null(EmailSubmission.TryCreate(Sender,address,["b@example.net"],"Hello","Body","key"));
            Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",[address],"Hello","Body","key"));
        }
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net","b@EXAMPLE.NET"],"Hello","Body","key"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",null,"Hello","Body","key"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",[],"Hello","Body","key"));
        foreach (var subject in new string?[] {null,"","  ","Hello\r\nBcc: x@example.net","Hello\tWorld","Hello\u2028World","\ud800"})
            Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],subject,"Body","key"));
        foreach (var body in new string?[] {null,"","\u0000","One\rTwo","\ud800","\u007f","\u0085"})
            Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello",body,"key"));
        foreach (var key in new string?[] {null,""," key","a b","a/b","é","a\r\nb",new string('a',129)})
            Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello","Body",key));
    }

    [Fact]
    public void Bounds_utf8_bytes_and_recipient_count()
    {
        var recipients = Enumerable.Range(0,20).Select(i=>$"r{i}@example.net").ToArray();
        Assert.NotNull(EmailSubmission.TryCreate(Sender,"a@example.com",recipients,new string('é',100),
            new string('é',16384),new string('a',128)));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",[..recipients,"extra@example.net"],"Hello","Body","key"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",recipients,new string('é',101),"Body","key"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",recipients,"Hello",new string('é',16385),"key"));
        Assert.NotNull(EmailSubmission.TryCreate(Sender,"a@example.com",["a@example.net"],"Hello","One\tTwo\nThree","key"));
    }

    [Fact]
    public void Supports_html_only_and_combined_content_with_versioned_fingerprints()
    {
        var html = EmailSubmission.TryCreate(Sender,"Sales@EXAMPLE.COM",["a@example.net"],"Hello",
            textBody:null,htmlBody:"<p>First\r\nSecond</p>",idempotencyKey:"html-1")!;
        Assert.Null(html.TextBody);
        Assert.Equal("<p>First\nSecond</p>",html.HtmlBody);

        var combined = EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello",
            textBody:"Fallback",htmlBody:"<p>First\nSecond</p>",idempotencyKey:"html-2")!;
        Assert.Equal("Fallback",combined.TextBody);
        Assert.Equal(html.HtmlBody,combined.HtmlBody);
        Assert.NotEqual(html.CopyFingerprint(),combined.CopyFingerprint());

        var equivalent = EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello",
            textBody:null,htmlBody:"<p>First\nSecond</p>",idempotencyKey:"different-key")!;
        Assert.Equal(html.CopyFingerprint(),equivalent.CopyFingerprint());
        var changed = EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello",
            textBody:null,htmlBody:"<p>First\nSecond!</p>",idempotencyKey:"html-1")!;
        Assert.NotEqual(html.CopyFingerprint(),changed.CopyFingerprint());

        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello",
            textBody:null,htmlBody:null,idempotencyKey:"empty"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello",
            textBody:null,htmlBody:"<p>Bad\u0000Content</p>",idempotencyKey:"control"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello",
            textBody:null,htmlBody:"<p>Bad\rContent</p>",idempotencyKey:"lone-cr"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello",
            textBody:null,htmlBody:"\ud800",idempotencyKey:"unicode"));
        Assert.Null(EmailSubmission.TryCreate(Sender,"a@example.com",["b@example.net"],"Hello",
            textBody:null,htmlBody:new string('x',EmailSubmission.MaximumBodyBytes+1),idempotencyKey:"large"));
    }

    [Fact]
    public void Payload_is_immutable_and_default_serialization_and_logging_are_redacted()
    {
        var input = new[] {"private@example.net"};
        var message = EmailSubmission.TryCreate(Sender,"private@example.com",input,"Private subject","Private body",
            "<p>Private HTML</p>","private-key")!;
        input[0]="changed@example.net";
        Assert.Equal("private@example.net",Assert.Single(message.Recipients));
        var fingerprint=message.CopyFingerprint();
        Array.Clear(fingerprint);
        Assert.NotEqual(fingerprint,message.CopyFingerprint());
        var serialized = JsonSerializer.Serialize(message);
        foreach (var sensitive in new[] {"private@example.com","private@example.net","Private subject","Private body","Private HTML","private-key"})
        {
            Assert.DoesNotContain(sensitive,serialized,StringComparison.Ordinal);
            Assert.DoesNotContain(sensitive,message.ToString(),StringComparison.Ordinal);
        }
    }
}
