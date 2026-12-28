using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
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
    public void Html_fingerprints_stay_byte_for_byte_pinned()
    {
        var html = EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello",
            textBody:null,htmlBody:"<p>First\nSecond</p>",idempotencyKey:"pin")!;
        Assert.Equal(2,html.FingerprintVersionNumber);
        Assert.Equal("88096b420ca5ede45978668078db3b855a834f1793028609275cb968ab07a0d5",
            Convert.ToHexStringLower(html.CopyFingerprint()));
        var both = EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello",
            textBody:"Fallback",htmlBody:"<p>First\nSecond</p>",idempotencyKey:"pin")!;
        Assert.Equal("af671ac3caae41df3968f0c0534aa894594b49c86962f83efe51ab932154b788",
            Convert.ToHexStringLower(both.CopyFingerprint()));
    }

    private static EmailSubmission? Addressed(string[]? to=null,string[]? cc=null,string[]? bcc=null,string[]? replyTo=null,
        string? text="One\nTwo",string? html="<p>One</p>")
        => EmailSubmission.TryCreate(Sender,"Sales@example.com",to??["a@example.net"],"Hello",text,html,"addressed",cc,bcc,replyTo);

    [Fact]
    public void Keeps_address_roles_in_envelope_order_with_pinned_v3_fingerprints()
    {
        var message=Addressed(cc:["c@EXAMPLE.ORG"],bcc:["b@example.net"],replyTo:["r@EXAMPLE.COM"])!;
        Assert.Equal(new[]{"a@example.net"},message.Recipients);
        Assert.Equal(new[]{"c@example.org"},message.Cc);
        Assert.Equal(new[]{"b@example.net"},message.Bcc);
        Assert.Equal(new[]{"r@example.com"},message.ReplyTo);
        Assert.Equal(new[]{"a@example.net","c@example.org","b@example.net"},message.EnvelopeRecipients);
        Assert.Equal(3,message.FingerprintVersionNumber);
        Assert.Equal("887126f5d62097a1eab230b9f86889a6d727a25d354e189652cf6bf4aa6f2993",
            Convert.ToHexStringLower(message.CopyFingerprint()));
        var text=Addressed(cc:["c@example.org"],text:"One",html:null)!;
        Assert.Equal(3,text.FingerprintVersionNumber);
        Assert.Equal("4de4919b1882478bb93aa5acf4b7acbe783ba7d1cb9ebd08d3619cb6e5bd0ecb",
            Convert.ToHexStringLower(text.CopyFingerprint()));
        var html=Addressed(replyTo:["r@example.com"],text:null)!;
        Assert.Equal(3,html.FingerprintVersionNumber);
        Assert.Equal("7b76b39eeb87ec98b45b490425a75560cba44cf0b66153f1ac48873382896c09",
            Convert.ToHexStringLower(html.CopyFingerprint()));
        var serialized=JsonSerializer.Serialize(message);
        foreach(var address in new[]{"c@example.org","b@example.net","r@example.com"})
            Assert.DoesNotContain(address,serialized,StringComparison.Ordinal);
    }

    private static SubmissionAttachment Attachment(string name,string type,string content,Guid? upload=null)
    {
        var bytes=Encoding.UTF8.GetBytes(content);
        var descriptor=AttachmentDescriptor.TryCreate(name,type,bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)))!;
        return new(upload??Guid.NewGuid(),descriptor.Digest(),descriptor);
    }

    [Fact]
    public void Attachments_make_a_version_3_message_whose_fingerprint_covers_name_type_order_and_bytes()
    {
        var plain=EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello","One",null,"attached")!;
        var first=Attachment("Invoice 1.pdf","application/pdf","first");
        var second=Attachment("r\u00e9sum\u00e9.txt","text/plain","second file");
        var message=plain.WithAttachments([first,second])!;
        Assert.Equal(3,message.FingerprintVersionNumber);
        Assert.Equal("a578c55ddde6c04fa05aedd39394e136aba30cb559bd017a24dbe85faaf60b04",
            Convert.ToHexStringLower(message.CopyFingerprint()));
        Assert.Equal("5cb2d3c74413762d7eb474a82583981565d1e72a76cb2583cb95116791dffc21",
            Convert.ToHexStringLower(plain.WithAttachments([second,first])!.CopyFingerprint()));
        Assert.Equal(new[] {first.UploadId,second.UploadId},message.Attachments.Select(x=>x.UploadId));
        // Uploading the same files again and replaying the same key is the same message.
        Assert.Equal(message.CopyFingerprint(),
            plain.WithAttachments([first with {UploadId=Guid.NewGuid()},second])!.CopyFingerprint());
        foreach(var other in new[] {Attachment("Invoice 2.pdf","application/pdf","first"),
            Attachment("Invoice 1.pdf","application/x-pdf","first"),Attachment("Invoice 1.pdf","application/pdf","First")})
            Assert.NotEqual(message.CopyFingerprint(),plain.WithAttachments([other,second])!.CopyFingerprint());
        // None is the message without the member.
        Assert.Equal(plain.CopyFingerprint(),plain.WithAttachments([])!.CopyFingerprint());
        Assert.Equal(1,plain.WithAttachments([])!.FingerprintVersionNumber);
        var serialized=JsonSerializer.Serialize(message);
        Assert.DoesNotContain("Invoice",serialized,StringComparison.Ordinal);
        Assert.DoesNotContain(first.UploadId.ToString(),serialized,StringComparison.Ordinal);
    }

    [Fact]
    public void Attachments_are_bounded_and_never_repeated_and_join_the_unsubscribe_version()
    {
        var plain=EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello","One",null,"attached",
            unsubscribe:UnsubscribeRequest.TryCreate("custom","https://lists.example.com/u",null))!;
        var one=Attachment("Invoice 1.pdf","application/pdf","first");
        var message=plain.WithAttachments([one])!;
        Assert.Equal(5,message.FingerprintVersionNumber);
        Assert.Equal("79ed2c0ea397ccf50a833c93d1e9be907d1bfcaa2831b37de0a6187398db41d1",
            Convert.ToHexStringLower(message.CopyFingerprint()));
        var twenty=Enumerable.Range(0,20).Select(x=>Attachment($"{x}.txt","text/plain","x")).ToArray();
        Assert.NotNull(plain.WithAttachments(twenty));
        Assert.Null(plain.WithAttachments([..twenty,one]));
        Assert.Null(plain.WithAttachments([one,one with {DescriptorDigest=new byte[32]}]));
        Assert.Null(plain.WithAttachments([one with {UploadId=Guid.Empty}]));
        Assert.Null(plain.WithAttachments([one with {DescriptorDigest=new byte[31]}]));
    }

    [Fact]
    public void Empty_address_lists_keep_the_earlier_fingerprint()
    {
        var plain=EmailSubmission.TryCreate(Sender,"Sales@example.com",["a@example.net"],"Hello","One","addressed")!;
        var empty=Addressed(cc:[],bcc:[],replyTo:[],text:"One",html:null)!;
        Assert.Equal(1,empty.FingerprintVersionNumber);
        Assert.Equal(plain.CopyFingerprint(),empty.CopyFingerprint());
        Assert.Equal(2,Addressed(cc:[],bcc:[],replyTo:[])!.FingerprintVersionNumber);
    }

    [Fact]
    public void Address_roles_and_reply_to_change_the_fingerprint()
    {
        var values=new[]
        {
            Addressed(to:["a@example.net","x@example.net"]),
            Addressed(cc:["x@example.net"]),
            Addressed(bcc:["x@example.net"]),
            Addressed(replyTo:["x@example.net"]),
            Addressed(cc:["x@example.net","y@example.net"]),
            Addressed(cc:["y@example.net","x@example.net"]),
            Addressed(bcc:["x@example.net","y@example.net"]),
            Addressed(cc:["x@example.net"],bcc:["y@example.net"]),
            Addressed()
        };
        Assert.Equal(values.Length,values.Select(x=>Convert.ToHexString(x!.CopyFingerprint())).Distinct().Count());
    }

    [Fact]
    public void Bounds_addresses_across_roles_and_rejects_cross_list_duplicates()
    {
        static string[] Many(string prefix,int count)=>Enumerable.Range(0,count).Select(i=>$"{prefix}{i}@example.net").ToArray();
        var full=Addressed(to:Many("t",10),cc:Many("c",5),bcc:Many("b",5),replyTo:Many("r",5));
        Assert.NotNull(full);
        Assert.Equal(20,full.EnvelopeRecipients.Count);
        Assert.Null(Addressed(to:Many("t",10),cc:Many("c",5),bcc:Many("b",6)));
        Assert.Null(Addressed(to:Many("t",20),bcc:Many("b",1)));
        Assert.Null(Addressed(replyTo:Many("r",6)));
        Assert.Null(Addressed(to:[],bcc:["b@example.net"]));
        Assert.Null(Addressed(cc:["a@EXAMPLE.NET"]));
        Assert.Null(Addressed(bcc:["a@example.net"]));
        Assert.Null(Addressed(cc:["x@example.net"],bcc:["x@EXAMPLE.net"]));
        Assert.Null(Addressed(cc:["x@example.net","x@example.net"]));
        Assert.Null(Addressed(replyTo:["r@example.net","r@EXAMPLE.NET"]));
        foreach(var invalid in new[]{"","Name <x@example.net>","x@example.net\r\nBcc: y@example.net","x@localhost"})
        {
            Assert.Null(Addressed(cc:[invalid]));
            Assert.Null(Addressed(bcc:[invalid]));
            Assert.Null(Addressed(replyTo:[invalid]));
        }
        // Reply-To is not a recipient, so it may repeat one.
        Assert.NotNull(Addressed(replyTo:["a@example.net"]));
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
