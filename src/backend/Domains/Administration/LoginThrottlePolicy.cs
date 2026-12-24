using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Administration;

/// <summary>Chooses the throttle buckets of one sign-in attempt. The limit of each bucket prefix is enforced by the database.</summary>
public static class LoginThrottlePolicy
{
    /// <summary>Digest of the normalized client address. A whole IPv6 /64 is one client.</summary>
    public static string Client(IPAddress? address)
    {
        if (address is null) return Digest("unknown");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            bytes.AsSpan(8).Clear();
            address = new IPAddress(bytes);
        }
        return Digest(address.ToString());
    }

    public static string Name(Guid? tenantId, string? username) => Digest(tenantId?.ToString("N") + "/" + username);

    /// <summary>Buckets to reserve in order; the first refusal stops the attempt. Accounts and unknown names have
    /// the same shape and limits, so a refusal does not tell them apart.</summary>
    public static IReadOnlyList<string> Buckets(IPAddress? address, Guid? accountId, Guid? tenantId,
        string? username, byte[]? knownBrowser)
    {
        if (knownBrowser is not null) return ["device:" + Convert.ToHexString(knownBrowser)];
        var client = Client(address);
        if (accountId is { } id)
        {
            var account = id.ToString("N");
            return ["source-login:" + client, "login:" + account + ":" + client, "login-account:" + account];
        }
        var name = Name(tenantId, username);
        return ["source-login:" + client, "unknown:" + client + ":" + name, "unknown-account:" + name];
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
