using System.Net;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.MailHost.Hosting;
using static Rystem.CommunicationServices.MailHost.Hosting.HostSettings;

namespace Rystem.CommunicationServices.MailHost.Submission;

/// <summary>The settings of one submission host (009-FR-021). Off unless Submission:Enabled; a password is never
/// taken without TLS, there is nothing to choose.</summary>
public sealed record SubmissionOptions(bool Enabled, int HealthPort)
{
    public const int DefaultPort = 5870, DefaultImplicitTlsPort = 4650, DefaultHealthPort = 8081;
    public const int DefaultUploadBytes = 384 * 1024 * 1024, DefaultMessagesPerPrincipal = 4;

    public IPAddress ListenAddress { get; init; } = IPAddress.Any;
    /// <summary>Plaintext until STARTTLS.</summary>
    public int Port { get; init; }
    public int ImplicitTlsPort { get; init; }
    public string HostName { get; init; } = "";
    public ProxyProtocolSettings? Proxy { get; init; }
    public ConnectionLimits Limits { get; init; } = new();
    public int MaximumConnectionsPerPrincipal { get; init; }
    /// <summary>How long a client has to sign in.</summary>
    public TimeSpan LoginTimeout { get; init; }
    public TimeSpan FailureDelay { get; init; }
    /// <summary>Messages examined and stored at once: each is held in memory while it is.</summary>
    public int MaximumConcurrentMessages { get; init; }
    /// <summary>The bytes promised to messages being received and processed at once; each takes the largest size
    /// accepted, because DATA does not say how large it is.</summary>
    public long MaximumUploadBytes { get; init; }
    public long MaximumUploadBytesPerPrincipal { get; init; }
    /// <summary>How often a signed-in session is looked at again, whatever its client does.</summary>
    public TimeSpan Revalidate { get; init; }
    public TimeSpan Drain { get; init; }
    public string BufferDirectory { get; init; } = "";
    public bool RequireCertificate { get; init; }

    public static SubmissionOptions Read(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!string.Equals(configuration["MailHost:Role"], nameof(MailHostRole.Submission), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MailHost:Role must be 'submission'.");
        var testing = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var healthPort = Number(configuration, "Submission:HealthPort", DefaultHealthPort, testing ? 0 : 1, 65535);
        if (!configuration.GetValue<bool>("Submission:Enabled")) return new(false, healthPort);

        var host = Domains.Mail.HostName.Normalize(configuration["MailPlatform:SubmissionHostName"])
            ?? throw new InvalidOperationException(
                "Submission:Enabled needs MailPlatform:SubmissionHostName, the name of this server.");
        var concurrent = Number(configuration, "Submission:MaximumConcurrentMessages", 8, 1, 100);
        // A user's messages are held until they are processed, so their share also bounds the slots they can take.
        const int message = SubmissionService.MaximumMessageBytes;
        var share = Number(configuration, "Submission:MaximumUploadBytesPerPrincipal",
            Math.Clamp(concurrent / 2, 1, DefaultMessagesPerPrincipal) * message, message,
            Math.Max(1, concurrent - 1) * message);
        return new(true, healthPort)
        {
            ListenAddress = Listen(configuration, "Submission:ListenAddress"),
            Port = Number(configuration, "Submission:Port", DefaultPort, testing ? 0 : 1, 65535),
            ImplicitTlsPort = Number(configuration, "Submission:ImplicitTlsPort", DefaultImplicitTlsPort, testing ? 0 : 1, 65535),
            HostName = host,
            Proxy = ProxyProtocol(configuration),
            Limits = new(Number(configuration, "Submission:MaximumConnections", 2000, 1, 10_000),
                Number(configuration, "Submission:MaximumConnectionsPerSource", 50, 1, 1000),
                Number(configuration, "Submission:ConnectionsPerMinutePerSource", 300, 1, 10_000)),
            MaximumConnectionsPerPrincipal = Number(configuration, "Submission:MaximumConnectionsPerPrincipal", 30, 1, 1000),
            LoginTimeout = TimeSpan.FromSeconds(Number(configuration, "Submission:LoginTimeoutSeconds", 60, 1, 600)),
            FailureDelay = TimeSpan.FromMilliseconds(
                Number(configuration, "Submission:AuthenticationFailureDelayMilliseconds", 1000, testing ? 0 : 100, 10_000)),
            MaximumConcurrentMessages = concurrent,
            MaximumUploadBytesPerPrincipal = share,
            MaximumUploadBytes = Number(configuration, "Submission:MaximumUploadBytes", Math.Max(DefaultUploadBytes, share),
                share, int.MaxValue),
            // At most 30, so that a session that may not go on ends within a minute (009-AC-04).
            Revalidate = TimeSpan.FromSeconds(Number(configuration, "Submission:RevalidateSeconds", 30, 1, 30)),
            Drain = TimeSpan.FromSeconds(Number(configuration, "Submission:DrainSeconds", 30, 1, 600)),
            BufferDirectory = configuration["Submission:BufferDirectory"] is { Length: > 0 } directory
                ? directory : Path.GetTempPath(),
            RequireCertificate = !testing
        };
    }
}
