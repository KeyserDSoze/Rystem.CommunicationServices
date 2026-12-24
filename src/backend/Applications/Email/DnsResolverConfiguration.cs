using System.Net;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DnsResolverConfiguration
{
    public static DnsDomainResolver Create(string? address, int port, bool requireAuthenticatedData, bool allowSystemResolver)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            if (allowSystemResolver && !requireAuthenticatedData && port == 53)
                return new DnsDomainResolver();
            throw new InvalidOperationException("An explicit trusted EmailDns:ResolverAddress is required.");
        }
        if (!IPAddress.TryParse(address, out var ip) || port is < 1 or > 65535)
            throw new InvalidOperationException("DNS resolver must be a numeric unicast address and valid port.");
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (
            ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.Broadcast) || ip.IsIPv6Multicast ||
            (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                ip.GetAddressBytes()[0] is >= 224 and <= 239))
            throw new InvalidOperationException("DNS resolver must be a numeric unicast address and valid port.");
        return new DnsDomainResolver(new IPEndPoint(ip, port), requireAuthenticatedData);
    }
}
