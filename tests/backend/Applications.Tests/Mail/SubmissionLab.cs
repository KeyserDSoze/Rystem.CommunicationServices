using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The delivery lab with a mailbox user who owns the sending address, and the submission role of
/// deploy/database.</summary>
internal sealed class SubmissionLab : IAsyncDisposable
{
    public const string Address = "sender@mail.test";
    private readonly List<IAsyncDisposable> stores = [];

    public required DeliveryLab Delivery { get; init; }
    public required MailLab Mail { get; init; }
    /// <summary>False when another lab disposes the delivery lab.</summary>
    public bool OwnsDelivery { get; init; } = true;
    public Guid Tenant => Delivery.TenantId;
    public Guid Domain => Delivery.DomainId;
    public Guid Principal { get; private set; }
    public Guid Mailbox { get; private set; }
    public string Password { get; private set; } = "";
    public Guid Credential { get; private set; }
    public string SubmitRole { get; private set; } = "";
    public PostgresSubmissionStore Store { get; private set; } = null!;
    public FakeScanner Scanner { get; } = new();
    public MailIdentity Identity => new(Tenant, Principal, Credential, Address);

    public static async Task<SubmissionLab> CreateAsync(string scopedConnection, string schema,
        TransportKind? selected = TransportKind.PlatformRelay) =>
        await CreateAsync(await DeliveryLab.CreateAsync(scopedConnection, schema, selected), scopedConnection, schema);

    public static async Task<SubmissionLab> CreateAsync(DeliveryLab delivery, string scopedConnection, string schema,
        bool ownsDelivery = true)
    {
        var lab = new SubmissionLab
        {
            Delivery = delivery, Mail = await MailLab.CreateAsync(scopedConnection, schema), OwnsDelivery = ownsDelivery
        };
        lab.Principal = await lab.Mail.PrincipalAsync(lab.Tenant);
        lab.Mailbox = await lab.Mail.MailboxAsync(lab.Tenant, lab.Domain, Address, lab.Principal);
        (lab.Credential, lab.Password) = await lab.Mail.AppPasswordAsync(lab.Tenant, lab.Principal);
        await lab.Mail.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,malware_scan) VALUES ('{lab.Tenant}',0)");
        lab.SubmitRole = await lab.Mail.RoleAsync("rystem_mail_submit");
        lab.Store = new PostgresSubmissionStore(lab.SubmitRole);
        lab.stores.Add(lab.Store);
        await lab.Store.ValidateAsync(CancellationToken.None);
        return lab;
    }

    public SubmissionService Service(IContentScanner? scanner = null, IContentStore? content = null) =>
        new(Store, content ?? Mail.Content, scanner ?? Scanner, new SubmittedMimeReader(), TimeProvider.System);

    public static byte[] Message(string headers = "", string body = "Hello there.\r\n", string from = Address,
        string to = "first@example.org") => Encoding.Latin1.GetBytes(
        $"From: Anna <{from}>\r\nTo: {to}\r\nSubject: Submitted\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n{headers}\r\n{body}");

    public Task<SubmissionOutcome> SubmitAsync(byte[]? message = null, params string[] recipients) =>
        SubmitAsAsync(Address, message, recipients);

    public Task<SubmissionOutcome> SubmitAsAsync(string from, byte[]? message = null, params string[] recipients) =>
        Service().SubmitAsync(Identity, from, recipients.Length == 0 ? ["first@example.org"] : recipients,
            message ?? Message(from: from), CancellationToken.None);

    public async Task<Guid> EnqueueAsync(byte[]? message = null, params string[] recipients)
    {
        var outcome = await SubmitAsync(message, recipients);
        Assert.Equal(SubmissionStatus.Accepted, outcome.Status);
        return outcome.MessageId!.Value;
    }

    public DeliveryService Dispatcher(IDeliveryTransport transport, IContentStore? content = null, bool configured = true) =>
        new(Delivery.Store, new MimeKitEmailComposer(Delivery.Policy), Delivery.Signer, transport, Delivery.Policy,
            TimeProvider.System, Delivery.Credentials, new Business.Mail.RelayDestinationRules(true, true), () => 0.5,
            submitted: configured ? new PostgresSubmittedContentReader(Delivery.Store, content ?? Mail.Content) : null);

    public async ValueTask DisposeAsync()
    {
        foreach (var store in stores) await store.DisposeAsync();
        await Mail.DisposeAsync();
        if (OwnsDelivery) await Delivery.DisposeAsync();
    }

    internal sealed class FakeScanner : IContentScanner
    {
        public ContentScanOutcome Outcome { get; set; } = ContentScanOutcome.Clean;
        public int Scans { get; private set; }
        public Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct)
        {
            Scans++;
            return Task.FromResult(Outcome);
        }
        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }
}
