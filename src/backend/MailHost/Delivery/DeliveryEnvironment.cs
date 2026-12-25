using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.MailHost.Delivery;

/// <summary>Signs one message at a time: the signer refuses work while busy, and a delivery host runs several
/// attempts at once.</summary>
public sealed class QueuedSigner(CurrentDkimSigner signer) : IOutboxDkimSigner, IDisposable
{
    private readonly SemaphoreSlim turn = new(1, 1);

    public async Task<SignedOutboundEmail?> SignAsync(OutboxLease lease, OutboundEmail unsignedEmail, CancellationToken ct)
    {
        await turn.WaitAsync(ct);
        try { return await signer.SignAsync(lease, unsignedEmail, ct); }
        finally { turn.Release(); }
    }

    public async Task<bool> CanSignAsync(SigningSample sample, CancellationToken ct)
    {
        var from = "preflight@" + sample.DomainName;
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty, from));
        message.To.Add(new MailboxAddress(string.Empty, from));
        message.Subject = "Preflight";
        message.Body = new TextPart("plain") { Text = "Preflight" };
        using var bytes = new MemoryStream();
        await message.WriteToAsync(bytes, ct);
        await turn.WaitAsync(ct);
        try { return await signer.TrySignAsync(sample.TenantId, sample.DomainId, from, bytes.ToArray(), ct) is not null; }
        finally { turn.Release(); }
    }

    public void Dispose() => turn.Dispose();
}

/// <summary>Asks an HTTPS service that answers with the address it sees, from the local address being checked.</summary>
public sealed class DeliveryPreflightEnvironment(Uri? egress, QueuedSigner signer) : IPreflightEnvironment
{
    private const int MaximumBytes = 100;

    public async Task<IPAddress?> EgressAddressAsync(IPAddress local, CancellationToken ct)
    {
        if (egress is null) return null;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (context, token) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, local.AddressFamily, token);
                var socket = await DirectSockets.ConnectAsync(local,
                    new IPEndPoint(addresses[0], context.DnsEndPoint.Port), token);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var response = await client.GetAsync(egress, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) return null;
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaximumBytes + 1];
        var length = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > MaximumBytes) return null;
        // Some services answer in JSON with quotes.
        var text = Encoding.ASCII.GetString(buffer, 0, length).Trim().Trim('"');
        if (!IPAddress.TryParse(text, out var seen)) return null;
        return seen.IsIPv4MappedToIPv6 ? seen.MapToIPv4() : seen;
    }

    public Task<bool> CanSignAsync(SigningSample sample, CancellationToken ct) => signer.CanSignAsync(sample, ct);
}

/// <summary>Addresses this platform sends from: a recipient domain that points at them is never connected.</summary>
public sealed class OwnAddresses : IReadOnlyCollection<IPAddress>, ICollection<IPAddress>
{
    private readonly HashSet<IPAddress> addresses;

    public OwnAddresses(IEnumerable<IPAddress> configured) =>
        addresses = [.. configured, .. NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(x => x.GetIPProperties().UnicastAddresses).Select(x => x.Address)];

    public int Count { get { lock (addresses) return addresses.Count; } }
    public bool IsReadOnly => false;
    public void Add(IPAddress item) { lock (addresses) addresses.Add(item); }
    public bool Contains(IPAddress item) { lock (addresses) return addresses.Contains(item); }
    public bool Remove(IPAddress item) { lock (addresses) return addresses.Remove(item); }
    public void Clear() { lock (addresses) addresses.Clear(); }
    public void CopyTo(IPAddress[] array, int arrayIndex) { lock (addresses) addresses.CopyTo(array, arrayIndex); }
    public IEnumerator<IPAddress> GetEnumerator() { lock (addresses) return addresses.ToList().GetEnumerator(); }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
