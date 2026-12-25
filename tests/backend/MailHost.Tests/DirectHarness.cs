using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.Tests.Mail;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>One direct attempt: a synthetic signed message, a reserved route and a fence that records its use.</summary>
internal sealed class DirectHarness
{
    public const string Recipient = "first@example.org";
    public static readonly DirectTimeouts Quick =
        new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    public FakeDns Dns { get; } = new FakeDns().Mx("example.org", 10, "localhost").A("localhost", "127.0.0.1");
    public Guid Token { get; } = Guid.NewGuid();
    public IPAddress LocalAddress { get; set; } = IPAddress.Loopback;
    public string To { get; set; } = Recipient;
    public bool RefuseFence { get; set; }
    public int Fences { get; private set; }
    public ConcurrentQueue<IPEndPoint> Connected { get; } = new();

    public DirectRoute Route => new(Guid.NewGuid(), LocalAddress, IPAddress.Parse("198.51.100.7"), "out.platform.test",
        "bounce", DateTimeOffset.UtcNow);

    /// <param name="lab">False applies the destination rules of a real installation, and nothing is connected.</param>
    public Task<DeliveryResult> DeliverAsync(int port, bool lab = true, SmtpAdditionalTrust? trust = null,
        DirectTimeouts? timeouts = null, IPAddress[]? own = null, CancellationToken ct = default)
    {
        SocketConnect? recorded = lab ? null : (_, remote, _) =>
        {
            Connected.Enqueue(remote);
            throw new SocketException((int)SocketError.ConnectionRefused);
        };
        var transport = new DirectDeliveryTransport(Dns, new(port, lab, own ?? [], timeouts ?? Quick), trust, recorded);
        return transport.DeliverAsync(new(SyntheticMail.Create(To), null, [To], Route), _ =>
        {
            Fences++;
            return Task.FromResult(RefuseFence ? null : new HandoffGrant(Token, [To]));
        }, ct);
    }
}
