using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.Applications.Email;

// Trust exactly one explicit immediate peer, never change transport identity.
public sealed class TrustedPublicProxy
{
    private readonly IPAddress address;

    public TrustedPublicProxy(string value)
    {
        if(!TryAddress(value,out var parsed))
            throw new InvalidOperationException("Invalid trusted public proxy address.");
        address=parsed!;
    }

    private static bool TryAddress(string? value,out IPAddress? address)
    {
        address=null;
        if(value is not {Length:>=1 and <=45} || value.Contains('%') ||
            !IPAddress.TryParse(value,out var parsed) ||
            !string.Equals(parsed.ToString(),value,StringComparison.OrdinalIgnoreCase) ||
            parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) ||
            parsed.IsIPv4MappedToIPv6 || parsed.IsIPv6Multicast ||
            (parsed.AddressFamily==AddressFamily.InterNetwork && parsed.GetAddressBytes()[0]>=224))
            return false;
        address=parsed;
        return true;
    }

    public bool TryResolve(HttpContext http,out IPAddress? peer)
    {
        peer=http.Connection.RemoteIpAddress;
        if(peer is null || !(peer.IsIPv4MappedToIPv6?peer.MapToIPv4():peer).Equals(address)) return true;
        var values=http.Request.Headers["X-Forwarded-For"];
        if(!http.Request.IsHttps || values.Count!=1 || !TryAddress(values[0],out var client))
            return false;
        peer=client;
        return true;
    }
}
