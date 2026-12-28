using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>A claimed message with attachments and what signs and reads it: encrypted local content, a private spool and
/// a DKIM key of its own.</summary>
internal sealed class AttachmentMessages : IDisposable, IDkimSigningSnapshotStore
{
    public const string From = "sender@mail.test";
    public static readonly string[] To = ["first@example.org", "second@example.net"];
    private readonly DkimKeyProtector protector = new("test-kek", RandomNumberGenerator.GetBytes(32));
    private readonly DkimKeyIdentity identity;
    private readonly DkimSigningSnapshot snapshot;

    public AttachmentMessages()
    {
        identity = new(Tenant, Guid.NewGuid(), Guid.NewGuid(), "mail.test");
        snapshot = new(protector.Generate(identity), 0, 1);
        Root = Path.Combine(Path.GetTempPath(), "rystem-attachment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Root, "content"));
        Content = ContentStorageConfiguration.Create(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = Path.Combine(Root, "content"),
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        }).Build(), production: false)!;
        Spool = new OutboundSpool(Path.Combine(Root, "spool"));
    }

    public Guid Tenant { get; } = Guid.NewGuid();
    public string Root { get; }
    public IContentStore Content { get; }
    public OutboundSpool Spool { get; }
    public DomainAdmissionPolicy Policy { get; } = new(allowTestDomains: true);
    public MimeKitEmailComposer Composer => new(Policy, Spool);
    public CurrentDkimSigner Signer => new(this, new DkimMimeSigner(protector), Policy, Spool);

    public static AttachmentDescriptor Describe(string name, string type, byte[] content) =>
        AttachmentDescriptor.TryCreate(name, type, content.Length, Convert.ToHexString(SHA256.HashData(content)))!;

    public async Task<DeliveryAttachment> StoreAsync(string name, string type, Stream content, bool scanPending = false)
    {
        var id = Guid.NewGuid();
        var reference = await Content.PutAsync(new(Tenant, id), content, AttachmentPolicy.CeilingBytes, CancellationToken.None);
        return new(id, AttachmentDescriptor.TryCreate(name, type, reference.Length, reference.Sha256)!, reference, scanPending);
    }

    public Task<DeliveryAttachment> StoreAsync(string name, string type, byte[] content, bool scanPending = false) =>
        StoreAsync(name, type, new MemoryStream(content), scanPending);

    public OutboxLease Lease(IReadOnlyList<(Guid Id, AttachmentDescriptor Descriptor)> attachments, string? html = null,
        string[]? to = null)
    {
        var sender = Guid.NewGuid();
        var fence = new ApiKeySendFence(Tenant, Guid.NewGuid(), sender, identity.DomainId, From, identity.DomainName, 0, 0, 0,
            null, null);
        var submission = EmailSubmission.TryCreate(sender, From, to ?? To, "Attachments", "Body text", html, "attachments")!;
        if (attachments.Count > 0)
            submission = submission.WithAttachments(attachments
                .Select(x => new SubmissionAttachment(x.Id, x.Descriptor.Digest(), x.Descriptor)).ToArray())!;
        return new(new(Tenant, Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(2), 1, fence, submission);
    }

    public OutboxLease Lease(IReadOnlyList<DeliveryAttachment> attachments, string? html = null, string[]? to = null) =>
        Lease(attachments.Select(x => (x.UploadId, x.Descriptor)).ToArray(), html, to);

    public AttachmentContent[] Sources(IReadOnlyList<DeliveryAttachment> attachments) => attachments
        .Select(x => new AttachmentContent(x.Descriptor, ct => Content.OpenReadAsync(x.Content, 0, ct))).ToArray();

    /// <summary>Composed from stored content and DKIM signed, as the dispatcher hands it to a transport.</summary>
    public async Task<OutboundEmail> SignedAsync(IReadOnlyList<DeliveryAttachment> attachments, string? html = null)
    {
        var lease = Lease(attachments, html);
        using var unsigned = (await Composer.ComposeAsync(lease, DateTimeOffset.UtcNow, Sources(attachments), CancellationToken.None))!;
        return (await Signer.SignAsync(lease, unsigned, CancellationToken.None))!.Email;
    }

    /// <summary>For the independent verifier (tools/dkim/verify-fixtures.py): the wire and the public DNS record only.</summary>
    public void WriteFixture(string message, string directory)
    {
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, "attachments");
        File.Copy(message, prefix + ".eml", overwrite: true);
        File.WriteAllText(prefix + ".owner", identity.TxtName);
        File.WriteAllText(prefix + ".txt", snapshot.Key.PublicKey.TxtValue);
    }

    /// <summary>The attachments of a delivered message, after its DKIM signature was checked with the published key.</summary>
    public IReadOnlyList<(string Name, string Type, long Length, string Sha256)> Verify(Stream message)
    {
        using var parsed = MimeMessage.Load(message, persistent: true);
        var header = parsed.Headers[parsed.Headers.IndexOf(HeaderId.DkimSignature)];
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportRSAPublicKey(Convert.FromBase64String(snapshot.Key.PublicKey.PublicKey), out _);
        var verifier = new DkimVerifier(new Locator("v=DKIM1; k=rsa; p=" + Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo())));
        if (!verifier.Verify(parsed, header)) throw new InvalidOperationException("The DKIM signature does not verify.");
        var mixed = (Multipart)parsed.Body!;
        return mixed.Skip(1).Cast<MimePart>().Select(part =>
        {
            using var sink = new HashingSink();
            part.Content!.DecodeTo(sink);
            return (part.ContentDisposition!.FileName!, part.ContentType.MimeType.ToLowerInvariant(), sink.Count, sink.Sha256());
        }).ToArray();
    }

    public Task<DkimSigningSnapshot?> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct) =>
        Task.FromResult<DkimSigningSnapshot?>(snapshot);
    public Task<bool> IsCurrentAsync(DkimSigningSnapshot candidate, CancellationToken ct) => Task.FromResult(true);

    public void Dispose()
    {
        protector.Dispose();
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }

    private sealed class Locator(string txt) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector,
            CancellationToken cancellationToken = default) => GetPublicKey(txt);
        public override Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector,
            CancellationToken cancellationToken = default) => Task.FromResult(GetPublicKey(txt));
    }

    private sealed class HashingSink : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Count { get; private set; }
        public string Sha256() => Convert.ToHexStringLower(hash.GetCurrentHash());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count)
        {
            hash.AppendData(buffer, offset, count);
            Count += count;
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { hash.Dispose(); base.Dispose(disposing); }
    }
}
