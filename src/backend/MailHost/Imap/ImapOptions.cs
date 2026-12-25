using System.Net;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Inbound;
using static Rystem.CommunicationServices.MailHost.Hosting.HostSettings;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>The settings of one IMAP host (009-FR-009). Off unless Imap:Enabled; TLS only, there is nothing to choose.</summary>
public sealed record ImapOptions(bool Enabled, int HealthPort)
{
    public const int DefaultPort = 9930, DefaultHealthPort = 8081;
    public const int DefaultUploadBytes = 384 * 1024 * 1024, DefaultUploadBytesPerPrincipal = 96 * 1024 * 1024;

    public IPAddress ListenAddress { get; init; } = IPAddress.Any;
    public int Port { get; init; }
    public string HostName { get; init; } = "";
    public ProxyProtocolSettings? Proxy { get; init; }
    public ConnectionLimits Limits { get; init; } = new();
    public int MaximumConnectionsPerPrincipal { get; init; }
    /// <summary>How long a client has to sign in.</summary>
    public TimeSpan LoginTimeout { get; init; }
    public TimeSpan IdleTimeout { get; init; }
    /// <summary>How old the last look at the credential may be when a command runs (009-AC-04).</summary>
    public TimeSpan Revalidate { get; init; }
    /// <summary>How often an idling session looks at its folder without being told to (009-FR-016).</summary>
    public TimeSpan IdlePoll { get; init; }
    public TimeSpan FailureDelay { get; init; }
    public long MaximumAppendBytes { get; init; }
    /// <summary>The bytes of large messages being received or copied at once, by all sessions together.</summary>
    public long MaximumUploadBytes { get; init; }
    public long MaximumUploadBytesPerPrincipal { get; init; }
    public TimeSpan Drain { get; init; }
    /// <summary>How long one read or write of a transfer may take.</summary>
    public TimeSpan TransferTimeout { get; init; }
    /// <summary>A literal gets one <see cref="TransferTimeout"/> and then the time its length takes at this rate.</summary>
    public int MinimumTransferRate { get; init; }
    public TimeSpan SearchTimeout { get; init; }
    public string BufferDirectory { get; init; } = "";
    public bool RequireCertificate { get; init; }

    public static ImapOptions Read(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!string.Equals(configuration["MailHost:Role"], nameof(MailHostRole.Imap), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MailHost:Role must be 'imap'.");
        var testing = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var healthPort = Number(configuration, "Imap:HealthPort", DefaultHealthPort, testing ? 0 : 1, 65535);
        if (!configuration.GetValue<bool>("Imap:Enabled")) return new(false, healthPort);

        var host = Domains.Mail.HostName.Normalize(configuration["MailPlatform:ImapHostName"])
            ?? throw new InvalidOperationException("Imap:Enabled needs MailPlatform:ImapHostName, the name of this server.");
        TimeSpan Seconds(string key, int fallback, int minimum, int maximum) =>
            TimeSpan.FromSeconds(Number(configuration, key, fallback, minimum, maximum));
        var append = Number(configuration, "Imap:MaximumAppendBytes", MxOptions.PlatformMessageBytes, 1_048_576,
            MxOptions.PlatformMessageBytes);
        // One message of the largest size accepted always fits.
        var share = Number(configuration, "Imap:MaximumUploadBytesPerPrincipal", DefaultUploadBytesPerPrincipal, append,
            int.MaxValue);
        return new(true, healthPort)
        {
            ListenAddress = Listen(configuration, "Imap:ListenAddress"),
            Port = Number(configuration, "Imap:Port", DefaultPort, testing ? 0 : 1, 65535),
            HostName = host,
            Proxy = ProxyProtocol(configuration),
            Limits = new(Number(configuration, "Imap:MaximumConnections", 2000, 1, 10_000),
                Number(configuration, "Imap:MaximumConnectionsPerSource", 50, 1, 1000),
                Number(configuration, "Imap:ConnectionsPerMinutePerSource", 300, 1, 10_000)),
            MaximumConnectionsPerPrincipal = Number(configuration, "Imap:MaximumConnectionsPerPrincipal", 30, 1, 1000),
            LoginTimeout = Seconds("Imap:LoginTimeoutSeconds", 60, 1, 600),
            // Clients renew IDLE every 29 minutes: in production a session is kept at least 30 (009-FR-016).
            IdleTimeout = Seconds("Imap:IdleTimeoutSeconds", 1800, testing ? 1 : 1800, 86_400),
            Revalidate = Seconds("Imap:RevalidateSeconds", 30, testing ? 0 : 1, 30),
            IdlePoll = Seconds("Imap:IdlePollSeconds", 30, 1, 30),
            FailureDelay = TimeSpan.FromMilliseconds(
                Number(configuration, "Imap:AuthenticationFailureDelayMilliseconds", 1000, testing ? 0 : 100, 10_000)),
            MaximumAppendBytes = append,
            MaximumUploadBytesPerPrincipal = share,
            MaximumUploadBytes = Number(configuration, "Imap:MaximumUploadBytes", Math.Max(DefaultUploadBytes, share), share,
                int.MaxValue),
            Drain = Seconds("Imap:DrainSeconds", 30, 1, 600),
            TransferTimeout = Seconds("Imap:TransferTimeoutSeconds", 60, testing ? 1 : 10, 600),
            MinimumTransferRate = Number(configuration, "Imap:MinimumTransferBytesPerSecond", 16 * 1024, testing ? 1 : 1024,
                1_048_576),
            SearchTimeout = Seconds("Imap:SearchTimeoutSeconds", 30, 1, 600),
            BufferDirectory = configuration["Imap:BufferDirectory"] is { Length: > 0 } directory ? directory : Path.GetTempPath(),
            RequireCertificate = !testing
        };
    }
}
