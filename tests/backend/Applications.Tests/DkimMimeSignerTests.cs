using System.Security.Cryptography;
using System.Text;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

// The DKIM signing slot is process-wide: classes that sign must not run in parallel.
[Collection("DKIM signing")]
public sealed class DkimMimeSignerTests
{
    private static DkimKeyIdentity Identity() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "mail.example.net");
    private const string From = "sender@mail.example.net";

    private static byte[] Message(string from = From, string extra = "", bool multipart = false)
    {
        var headers = "From: " + from + "\r\nTo: recipient@example.org\r\nSubject: Synthetic DKIM test\r\n" +
            "Date: Sun, 06 Dec 2026 10:00:00 +0000\r\nMessage-Id: <test@mail.example.net>\r\n" +
            "MIME-Version: 1.0\r\n" + extra;
        var body = multipart
            ? "Content-Type: multipart/mixed; boundary=fixture\r\n\r\n--fixture\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nSynthetic body\r\n--fixture\r\nContent-Type: application/octet-stream\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=sample.bin\r\n\r\nAQIDBA==\r\n--fixture--\r\n"
            : "Content-Type: text/plain; charset=utf-8\r\n\r\nSynthetic body\r\n";
        return Encoding.UTF8.GetBytes(headers + body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Signed_wire_format_is_exported_for_independent_verification(bool multipart)
    {
        using var protector = new DkimKeyProtector("test-kek", RandomNumberGenerator.GetBytes(32));
        var identity = Identity();
        var key = protector.Generate(identity);
        var original = Message(multipart: multipart);
        var snapshot = original.ToArray();
        var signed = new DkimMimeSigner(protector).Sign(original, key, identity, From);
        var wire = Encoding.ASCII.GetString(signed);
        Assert.Contains("DKIM-Signature:", wire, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("a=rsa-sha256", wire);
        Assert.Contains("d=" + identity.DomainName, wire);
        Assert.Contains("s=" + identity.Selector, wire);
        Assert.Contains("Synthetic body", wire);
        Assert.DoesNotContain("\n", wire.Replace("\r\n", ""));
        Assert.Equal(snapshot, original);
        if (multipart) Assert.Contains("AQIDBA==", wire);
        var directory = Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR");
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
            var prefix = Path.Combine(directory, multipart ? "multipart" : "plain");
            File.WriteAllBytes(prefix + ".eml", signed);
            File.WriteAllText(prefix + ".owner", identity.TxtName);
            File.WriteAllText(prefix + ".txt", key.PublicKey.TxtValue);
        }
    }

    [Theory]
    [InlineData("other@mail.example.net", "")]
    [InlineData("sender@other.example.net", "")]
    [InlineData("sender@mail.example.net, other@mail.example.net", "")]
    [InlineData(From, "From: other@mail.example.net\r\n")]
    [InlineData(From, "Bcc: hidden@example.org\r\n")]
    [InlineData(From, "DKIM-Signature: v=1; b=invalid\r\n")]
    [InlineData(From, "Sender: other@mail.example.net\r\n")]
    [InlineData(From, "Resent-From: other@mail.example.net\r\n")]
    [InlineData(From, "Return-Path: <other@mail.example.net>\r\n")]
    [InlineData(From, "Received: by invalid.example.net\r\n")]
    [InlineData(From, "ARC-Seal: i=1; b=invalid\r\n")]
    [InlineData(From, "Authentication-Results: invalid.example.net; dkim=pass\r\n")]
    [InlineData(From, "Subject: ambiguous\r\n")]
    public void Ambiguous_or_unauthorized_sender_and_preexisting_signatures_are_rejected(string from, string extra)
    {
        using var protector = new DkimKeyProtector("test-kek", RandomNumberGenerator.GetBytes(32));
        var identity = Identity();
        var key = protector.Generate(identity);
        Assert.Throws<ArgumentException>(() => new DkimMimeSigner(protector).Sign(Message(from, extra), key, identity, From));
    }

    [Fact]
    public void Wrong_context_or_unbounded_input_is_rejected()
    {
        using var protector = new DkimKeyProtector("test-kek", RandomNumberGenerator.GetBytes(32));
        var identity = Identity();
        var key = protector.Generate(identity);
        var signer = new DkimMimeSigner(protector);
        Assert.Throws<CryptographicException>(() => signer.Sign(Message(), key, identity with { TenantId = Guid.NewGuid() }, From));
        Assert.Throws<ArgumentException>(() => signer.Sign(Message("sender@other.example.net"), key, identity, "sender@other.example.net"));
        Assert.Throws<ArgumentException>(() => signer.Sign([], key, identity, From));
        Assert.Throws<ArgumentException>(() => signer.Sign(new byte[10 * 1024 * 1024 + 1], key, identity, From));
    }

    [Fact]
    public void Composed_cc_and_reply_to_are_covered_by_the_signature_without_bcc()
    {
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=Identity() with {DomainName="mail.test"};
        var sender=Guid.NewGuid();
        var fence=new ApiKeySendFence(identity.TenantId,Guid.NewGuid(),sender,identity.DomainId,"sender@mail.test",
            identity.DomainName,0,0,0,null,null);
        var submission=EmailSubmission.TryCreate(sender,fence.Address,["recipient@example.org"],"Subject","Body",null,"sign",
            ["copy@example.org"],["hidden@example.net"],["replies@example.net"])!;
        var lease=new OutboxLease(new(identity.TenantId,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission);
        var unsigned=new MimeKitEmailComposer(new DomainAdmissionPolicy(true)).Compose(lease,DateTimeOffset.UtcNow)!;
        var signed=new DkimMimeSigner(protector).Sign(unsigned.CopyMime(),protector.Generate(identity),identity,fence.Address);
        using var message=MimeKit.MimeMessage.Load(new MemoryStream(signed));
        var covered=message.Headers["DKIM-Signature"]!.Split(';').Select(x=>x.Trim()).Single(x=>x.StartsWith("h=",StringComparison.Ordinal));
        var names=covered[2..].Split(':').Select(x=>x.Trim().ToLowerInvariant()).ToArray();
        Assert.Contains("cc",names);
        Assert.Contains("reply-to",names);
        Assert.Equal("copy@example.org",Assert.Single(message.Cc.Mailboxes).Address);
        Assert.Equal("replies@example.net",Assert.Single(message.ReplyTo.Mailboxes).Address);
        Assert.DoesNotContain("hidden",Encoding.ASCII.GetString(signed),StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("name-ascii","Acme, Inc. \"Billing\"")]
    [InlineData("name-unicode","Ufficio Fatturazione \u2013 Citt\u00e0 di Forl\u00ec, societ\u00e0 per azioni")]
    public void Sender_name_is_covered_by_the_signature(string fixture,string name)
    {
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=Identity() with {DomainName="mail.test"};
        var sender=Guid.NewGuid();
        var fence=new ApiKeySendFence(identity.TenantId,Guid.NewGuid(),sender,identity.DomainId,"sender@mail.test",
            identity.DomainName,0,0,0,null,null);
        var submission=EmailSubmission.TryCreate(sender,fence.Address,["recipient@example.org"],"Synthetic DKIM test",
            "Synthetic body",null,"sign")!;
        var lease=new OutboxLease(new(identity.TenantId,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission,name);
        var unsigned=new MimeKitEmailComposer(new DomainAdmissionPolicy(true)).Compose(lease,DateTimeOffset.UtcNow)!;
        var key=protector.Generate(identity);
        var signed=new DkimMimeSigner(protector).Sign(unsigned.CopyMime(),key,identity,fence.Address);
        using var message=MimeMessage.Load(new MemoryStream(signed));
        Assert.Equal(name,Assert.Single(message.From.Mailboxes).Name);
        var header=message.Headers[message.Headers.IndexOf(HeaderId.DkimSignature)];
        // The published p= value is a PKCS#1 key; MimeKit's locator reads SubjectPublicKeyInfo.
        using var rsa=RSA.Create();
        rsa.ImportRSAPublicKey(Convert.FromBase64String(key.PublicKey.PublicKey),out _);
        var verifier=new DkimVerifier(new Locator("v=DKIM1; k=rsa; p="+Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo())));
        Assert.True(verifier.Verify(message,header));
        var from=(MailboxAddress)message.From[0];
        from.Name="Someone else";
        Assert.False(verifier.Verify(message,header));
        var directory=Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR");
        if(directory is not null)
        {
            Directory.CreateDirectory(directory);
            var prefix=Path.Combine(directory,fixture);
            File.WriteAllBytes(prefix+".eml",signed);
            File.WriteAllText(prefix+".owner",identity.TxtName);
            File.WriteAllText(prefix+".txt",key.PublicKey.TxtValue);
        }
    }

    private sealed class Locator(string txt) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods,string domain,string selector,
            CancellationToken cancellationToken=default) => GetPublicKey(txt);
        public override Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods,string domain,string selector,
            CancellationToken cancellationToken=default) => Task.FromResult(GetPublicKey(txt));
    }

    [Fact]
    public async Task Signature_is_discarded_when_snapshot_changes_and_policy_is_rechecked()
    {
        using var protector = new DkimKeyProtector("test-kek", RandomNumberGenerator.GetBytes(32));
        var identity = Identity() with { DomainName = "mail.example" };
        var snapshot = new DkimSigningSnapshot(protector.Generate(identity), 3, 5);
        var store = new TestSigningStore(snapshot);
        var mime = Message("sender@mail.example");
        var signer = new CurrentDkimSigner(store, new DkimMimeSigner(protector), new DomainAdmissionPolicy(true));
        Assert.Null(await signer.TrySignAsync(identity.TenantId, identity.DomainId, "sender@mail.example", mime, CancellationToken.None));
        Assert.Equal(1, store.Rechecks);
        store.Current = true;
        Assert.NotNull(await signer.TrySignAsync(identity.TenantId, identity.DomainId, "sender@mail.example", mime, CancellationToken.None));
        Assert.Equal(2, store.Rechecks);
        var production = new CurrentDkimSigner(store, new DkimMimeSigner(protector), new DomainAdmissionPolicy());
        Assert.Null(await production.TrySignAsync(identity.TenantId, identity.DomainId, "sender@mail.example", mime, CancellationToken.None));
        Assert.Equal(2, store.Rechecks);
    }

    [Fact]
    public async Task Outbox_signing_returns_exact_current_revision_and_rejects_mismatched_fence()
    {
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=Identity() with {DomainName="mail.test"};
        var snapshot=new DkimSigningSnapshot(protector.Generate(identity),3,5);
        var store=new TestSigningStore(snapshot){Current=true};
        var policy=new DomainAdmissionPolicy(true);
        var signer=new CurrentDkimSigner(store,new DkimMimeSigner(protector),policy);
        var sender=Guid.NewGuid();
        var fence=new ApiKeySendFence(identity.TenantId,Guid.NewGuid(),sender,identity.DomainId,"sender@mail.test",
            identity.DomainName,0,0,3,null,null);
        var submission=EmailSubmission.TryCreate(sender,fence.Address,["recipient@example.org"],"Subject","Body","sign")!;
        var lease=new OutboxLease(new(identity.TenantId,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission);
        var composer=new MimeKitEmailComposer(policy);
        var unsigned=composer.Compose(lease,DateTimeOffset.UtcNow)!;
        var signed=await signer.SignAsync(lease,unsigned,CancellationToken.None);
        Assert.NotNull(signed);
        Assert.Equal(new DkimHandoffRevision(identity.TenantId,identity.DomainId,identity.KeyId,3,5),signed.Revision);
        Assert.Same(unsigned.Envelope,signed.Email.Envelope);
        Assert.Contains("DKIM-Signature:",Encoding.ASCII.GetString(signed.Email.CopyMime()),StringComparison.OrdinalIgnoreCase);
        var changed=lease with {Fence=fence with {DomainVersion=4}};
        Assert.Null(await signer.SignAsync(changed,unsigned,CancellationToken.None));
        Assert.Null(await signer.SignAsync(lease with {Reference=lease.Reference with {MessageId=Guid.NewGuid()}},unsigned,CancellationToken.None));
        store.Current=false;
        Assert.Null(await signer.SignAsync(lease,unsigned,CancellationToken.None));
    }

    private sealed class TestSigningStore(DkimSigningSnapshot snapshot) : IDkimSigningSnapshotStore
    {
        public bool Current { get; set; }
        public int Rechecks { get; private set; }
        public Task<DkimSigningSnapshot?> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct) =>
            Task.FromResult<DkimSigningSnapshot?>(snapshot);
        public Task<bool> IsCurrentAsync(DkimSigningSnapshot candidate, CancellationToken ct)
        {
            Assert.Same(snapshot, candidate);
            Rechecks++;
            return Task.FromResult(Current);
        }
    }
}
