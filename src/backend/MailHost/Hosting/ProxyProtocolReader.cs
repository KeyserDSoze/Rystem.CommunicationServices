using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>MailHost:ProxyProtocol (007). Null means Off: the TCP peer is the client.</summary>
public sealed record ProxyProtocolSettings(IReadOnlyList<IPNetwork> TrustedPeers);

/// <summary>The PROXY protocol version 2 header, honoured only from a trusted peer (004-FR-022). Exactly its octets
/// are read, so whatever the client sent after it stays in the socket.</summary>
public static class ProxyProtocolReader
{
    private const int MaximumAddressBytes = 2048;
    private static ReadOnlySpan<byte> Signature => [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    public static bool Trusted(ProxyProtocolSettings settings, IPAddress peer) =>
        settings.TrustedPeers.Any(x => x.Contains(peer));

    /// <returns>The client's address, or null when the header is missing or wrong.</returns>
    public static async Task<IPAddress?> ReadAsync(Socket socket, IPAddress peer, CancellationToken ct)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var header = new byte[16];
        await stream.ReadExactlyAsync(header, ct);
        if (!header.AsSpan(0, 12).SequenceEqual(Signature) || header[12] is not (0x20 or 0x21)) return null;
        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(14));
        if (length > MaximumAddressBytes) return null;
        var addresses = new byte[length];
        await stream.ReadExactlyAsync(addresses, ct);
        // LOCAL: the proxy checks the service for itself.
        if (header[12] == 0x20) return peer;
        return header[13] switch
        {
            0x11 when length >= 12 => new IPAddress(addresses.AsSpan(0, 4)),
            0x21 when length >= 36 => Unmapped(new IPAddress(addresses.AsSpan(0, 16))),
            _ => null
        };

        static IPAddress Unmapped(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }
}
