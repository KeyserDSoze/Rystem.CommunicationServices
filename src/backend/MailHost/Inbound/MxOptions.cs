using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.MailHost.Hosting;

namespace Rystem.CommunicationServices.MailHost.Inbound;

public enum MxMode { FeedbackOnly, Full }

/// <summary>The settings of one MX host (004). Off unless Mx:Enabled; then the mode is stated, never assumed.</summary>
public sealed record MxOptions(bool Enabled, MxMode Mode, IPAddress ListenAddress, int Port, int HealthPort,
    string HostName, ProxyProtocolSettings? Proxy, ConnectionLimits Limits, TimeSpan Drain, string BufferDirectory,
    bool RequireCertificate)
{
    public const int DefaultPort = 2525, DefaultHealthPort = 8081;

    public static MxOptions Read(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!string.Equals(configuration["MailHost:Role"], nameof(MailHostRole.Mx), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MailHost:Role must be 'mx'.");
        var testing = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var healthPort = Number(configuration, "Mx:HealthPort", DefaultHealthPort, testing ? 0 : 1, 65535);
        if (!configuration.GetValue<bool>("Mx:Enabled"))
            return new(false, default, IPAddress.Any, 0, healthPort, "", null, new(), TimeSpan.Zero, "", false);

        var mode = configuration["Mx:Mode"] switch
        {
            var x when string.Equals(x, nameof(MxMode.FeedbackOnly), StringComparison.OrdinalIgnoreCase) => MxMode.FeedbackOnly,
            var x when string.Equals(x, nameof(MxMode.Full), StringComparison.OrdinalIgnoreCase) =>
                throw new InvalidOperationException("Mx:Mode Full is not released yet."),
            _ => throw new InvalidOperationException("Mx:Enabled needs Mx:Mode, which is FeedbackOnly or Full.")
        };
        var host = Domains.Mail.HostName.Normalize(configuration["MailPlatform:MxHostName"])
            ?? throw new InvalidOperationException("Mx:Enabled needs MailPlatform:MxHostName, the name of this server.");
        var address = Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        if (configuration["Mx:ListenAddress"] is { Length: > 0 } listen && !IPAddress.TryParse(listen, out address!))
            throw new InvalidOperationException("Mx:ListenAddress is an IP address.");
        var limits = new ConnectionLimits(Number(configuration, "Mx:MaximumConnections", 500, 1, 10_000),
            Number(configuration, "Mx:MaximumConnectionsPerSource", 10, 1, 1000),
            Number(configuration, "Mx:ConnectionsPerMinutePerSource", 60, 1, 10_000));
        return new(true, mode, address, Number(configuration, "Mx:Port", DefaultPort, testing ? 0 : 1, 65535), healthPort,
            host, ProxySettings(configuration), limits,
            TimeSpan.FromSeconds(Number(configuration, "Mx:DrainSeconds", 120, 1, 600)),
            configuration["Mx:BufferDirectory"] is { Length: > 0 } directory ? directory : Path.GetTempPath(),
            !testing);
    }

    private static int Number(IConfiguration configuration, string key, int fallback, int minimum, int maximum)
    {
        var text = configuration[key];
        if (string.IsNullOrEmpty(text)) return fallback;
        return int.TryParse(text, out var value) && value >= minimum && value <= maximum
            ? value : throw new InvalidOperationException($"{key} is between {minimum} and {maximum}.");
    }

    private static ProxyProtocolSettings? ProxySettings(IConfiguration configuration)
    {
        var mode = configuration["MailHost:ProxyProtocol:Mode"];
        if (string.IsNullOrEmpty(mode) || mode.Equals("Off", StringComparison.OrdinalIgnoreCase)) return null;
        if (!mode.Equals("Required", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MailHost:ProxyProtocol:Mode is Off or Required.");
        var section = configuration.GetSection("MailHost:ProxyProtocol:TrustedPeers");
        var values = section.Value is { } text ? [text] : section.GetChildren().Select(x => x.Value ?? "").ToArray();
        var peers = values.SelectMany(x => x.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(Network).ToArray();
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
