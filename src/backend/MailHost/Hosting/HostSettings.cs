using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>Settings every listener role reads the same way.</summary>
public static class HostSettings
{
    public static string[] Values(IConfiguration configuration, string key)
    {
        var section = configuration.GetSection(key);
        var values = section.Value is { Length: > 0 } text ? [text] : section.GetChildren().Select(x => x.Value ?? "").ToArray();
        return values.SelectMany(x => x.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
    }

    public static int Number(IConfiguration configuration, string key, int fallback, int minimum, int maximum)
    {
        var text = configuration[key];
        if (string.IsNullOrEmpty(text)) return fallback;
        return int.TryParse(text, out var value) && value >= minimum && value <= maximum
            ? value : throw new InvalidOperationException($"{key} is between {minimum} and {maximum}.");
    }

    public static IPAddress Listen(IConfiguration configuration, string key)
    {
        var address = Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        return configuration[key] is { Length: > 0 } listen && !IPAddress.TryParse(listen, out address!)
            ? throw new InvalidOperationException(key + " is an IP address.") : address;
    }

    /// <summary>MailHost:ProxyProtocol (007).</summary>
    public static ProxyProtocolSettings? ProxyProtocol(IConfiguration configuration)
    {
        var mode = configuration["MailHost:ProxyProtocol:Mode"];
        if (string.IsNullOrEmpty(mode) || mode.Equals("Off", StringComparison.OrdinalIgnoreCase)) return null;
        if (!mode.Equals("Required", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MailHost:ProxyProtocol:Mode is Off or Required.");
        var peers = Values(configuration, "MailHost:ProxyProtocol:TrustedPeers").Select(Network).ToArray();
        return peers.Length > 0 ? new(peers)
            : throw new InvalidOperationException("MailHost:ProxyProtocol:Mode Required needs TrustedPeers.");
    }

    private static IPNetwork Network(string value)
    {
        if (value.Contains('/') && IPNetwork.TryParse(value, out var network)) return network;
        return IPAddress.TryParse(value, out var address)
            ? new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)
            : throw new InvalidOperationException("TrustedPeers lists addresses or networks.");
    }
}
