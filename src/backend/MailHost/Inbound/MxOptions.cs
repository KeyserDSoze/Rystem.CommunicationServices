using System.Net;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.MailHost.Hosting;
using static Rystem.CommunicationServices.MailHost.Hosting.HostSettings;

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
        var address = Listen(configuration, "Mx:ListenAddress");
        var full = mode == MxMode.Full;
        // A Full listener can hold that many large messages at once: its temporary space is sized for it.
        var limits = new ConnectionLimits(Number(configuration, "Mx:MaximumConnections", full ? 100 : 500, 1, 10_000),
            Number(configuration, "Mx:MaximumConnectionsPerSource", 10, 1, 1000),
            Number(configuration, "Mx:ConnectionsPerMinutePerSource", 60, 1, 10_000));
        var options = new MxOptions(true, mode, address,
            Number(configuration, "Mx:Port", DefaultPort, testing ? 0 : 1, 65535), healthPort, host,
            ProxyProtocol(configuration), limits,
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
}
