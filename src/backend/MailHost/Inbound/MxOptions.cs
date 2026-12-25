using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.MailHost.Hosting;

namespace Rystem.CommunicationServices.MailHost.Inbound;

public enum MxMode { FeedbackOnly, Full }

/// <summary>The settings of one MX host (004). Off unless Mx:Enabled; then the mode is stated, never assumed.</summary>
public sealed record MxOptions(bool Enabled, MxMode Mode, IPAddress ListenAddress, int Port, int HealthPort,
    string HostName, ProxyProtocolSettings? Proxy, ConnectionLimits Limits, TimeSpan Drain, string BufferDirectory,
    bool RequireCertificate)
{
    public long MaximumMessageBytes { get; init; }
    /// <summary>Who receives mail for "&lt;Postmaster&gt;" without a domain; default postmaster at this host.</summary>
    public string? PostmasterAddress { get; init; }
    public IReadOnlyList<string> BlockLists { get; init; } = [];

    public const int DefaultPort = 2525, DefaultHealthPort = 8081;
    /// <summary>The composed MIME ceiling of 001 (004-FR-009).</summary>
    public const int PlatformMessageBytes = 75_497_472;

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
            var x when string.Equals(x, nameof(MxMode.Full), StringComparison.OrdinalIgnoreCase) => MxMode.Full,
            _ => throw new InvalidOperationException("Mx:Enabled needs Mx:Mode, which is FeedbackOnly or Full.")
        };
        var host = Domains.Mail.HostName.Normalize(configuration["MailPlatform:MxHostName"])
            ?? throw new InvalidOperationException("Mx:Enabled needs MailPlatform:MxHostName, the name of this server.");
        var address = Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        if (configuration["Mx:ListenAddress"] is { Length: > 0 } listen && !IPAddress.TryParse(listen, out address!))
            throw new InvalidOperationException("Mx:ListenAddress is an IP address.");
        var full = mode == MxMode.Full;
        // A Full listener can hold that many large messages at once: its temporary space is sized for it.
        var limits = new ConnectionLimits(Number(configuration, "Mx:MaximumConnections", full ? 100 : 500, 1, 10_000),
            Number(configuration, "Mx:MaximumConnectionsPerSource", 10, 1, 1000),
            Number(configuration, "Mx:ConnectionsPerMinutePerSource", 60, 1, 10_000));
        var options = new MxOptions(true, mode, address,
            Number(configuration, "Mx:Port", DefaultPort, testing ? 0 : 1, 65535), healthPort, host,
            ProxySettings(configuration), limits,
            TimeSpan.FromSeconds(Number(configuration, "Mx:DrainSeconds", 120, 1, 600)),
            configuration["Mx:BufferDirectory"] is { Length: > 0 } directory ? directory : Path.GetTempPath(),
            !testing);
        return !full ? options : options with
        {
            MaximumMessageBytes = Number(configuration, "Mx:MaximumMessageBytes", PlatformMessageBytes, 1_048_576, PlatformMessageBytes),
            PostmasterAddress = configuration["Mx:PostmasterAddress"] is { Length: > 0 } postmaster
                ? RecipientAddress.TryParse(postmaster)?.Value
                    ?? throw new InvalidOperationException("Mx:PostmasterAddress is an e-mail address.")
                : null,
            BlockLists = Values(configuration, "Mx:BlockLists").Select(x => Domains.Mail.HostName.Normalize(x)
                ?? throw new InvalidOperationException("Mx:BlockLists names DNS zones.")).ToArray()
        };
    }

    private static string[] Values(IConfiguration configuration, string key)
    {
        var section = configuration.GetSection(key);
        var values = section.Value is { Length: > 0 } text ? [text] : section.GetChildren().Select(x => x.Value ?? "").ToArray();
        return values.SelectMany(x => x.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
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
