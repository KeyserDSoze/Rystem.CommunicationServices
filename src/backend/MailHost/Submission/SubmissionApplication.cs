using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Filtering;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Smtp;

namespace Rystem.CommunicationServices.MailHost.Submission;

/// <summary>The two listeners of submission: STARTTLS and implicit TLS. They drain together.</summary>
public sealed record SubmissionListeners(TcpListenerService StartTls, TcpListenerService ImplicitTls)
    : IHostedLifecycleService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await StartTls.StartAsync(cancellationToken);
        await ImplicitTls.StartAsync(cancellationToken);
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(StartTls.StopAsync(cancellationToken), ImplicitTls.StopAsync(cancellationToken));
}

/// <summary>The submission role (009): authenticated SMTP and a private health port, over two restricted database
/// roles, object storage and the scanner. It queues mail; delivery hosts send it.</summary>
public static class SubmissionApplication
{
    public static SmtpProfile Profile(SubmissionOptions options, bool implicitTls) =>
        new(options.HostName, CertificateUsage.Submission, SubmissionService.MaximumMessageBytes,
            EmailSubmission.MaximumRecipients)
        {
            ImplicitTls = implicitTls, SignInTimeout = options.LoginTimeout, SignInFailureDelay = options.FailureDelay,
            BufferDirectory = options.BufferDirectory, MemoryBufferBytes = 128 * 1024, Revalidate = options.Revalidate,
            DataDeadline = TimeSpan.FromMinutes(10)
        };

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        // A wrong setting stops the process before anything listens.
        var options = SubmissionOptions.Read(builder.Configuration, builder.Environment);
        builder.WebHost.ConfigureKestrel(x => x.ListenAnyIP(options.HealthPort));
        if (options.Enabled) Add(builder, options);
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", async (IServiceProvider services, CancellationToken ct) =>
            await ReadyAsync(services, options, ct) ? Results.Ok() : Results.StatusCode(503));
        // Both ports share one count.
        if (options.Enabled)
            app.MapConnectionMetrics(services => services.GetRequiredService<SubmissionListeners>().StartTls.Connections);
        return app;
    }

    private static void Add(WebApplicationBuilder builder, SubmissionOptions options)
    {
        var configuration = builder.Configuration;
        _ = MailDatabase.Managed(configuration);
        string Connection(string name) => configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Submission:Enabled needs ConnectionStrings:{name}.");
        var auth = Connection("PostgresMailAuth");
        var submit = Connection("PostgresMailSubmit");
        var content = ContentStorageConfiguration.Create(configuration, builder.Environment.IsProduction())
            ?? throw new InvalidOperationException("Submission:Enabled needs ContentStorage:Mode.");
        // Without a scanner, organizations that require one cannot send.
        var scanner = ContentScannerConfiguration.Create(configuration);
        var credentials = MailDatabase.Create(configuration, "PostgresMailAuth", auth);
        var submissions = MailDatabase.Create(configuration, "PostgresMailSubmit", submit);
        var services = builder.Services;
        services.AddCertificateSource(configuration);
        services.AddSingleton(_ => new PostgresMailCredentialStore(credentials));
        services.AddTokenAuthentication(configuration);
        services.AddSingleton(_ => new PostgresSubmissionStore(submissions));
        // Null without a configured filter. A wrong setting stops the process before anything listens.
        services.AddSingleton(x => ContentFilterConfiguration.Create(configuration,
            x.GetRequiredService<ILogger<RspamdContentFilter>>())!);
        // Before the listeners: nothing is accepted until the process has shown that it can do its work safely.
        services.AddHostedService(x => new Startup(options, x.GetRequiredService<PostgresMailCredentialStore>(),
            x.GetRequiredService<PostgresSubmissionStore>(), x.GetRequiredService<ICertificateSource>()));
        services.AddSingleton(x =>
        {
            var logger = x.GetRequiredService<ILoggerFactory>().CreateLogger<SmtpSession>();
            var certificates = x.GetRequiredService<ICertificateSource>();
            var authentication = new SubmissionAuthentication(x.GetRequiredService<IMailAuthenticator>(),
                new SubmissionService(x.GetRequiredService<PostgresSubmissionStore>(), content, scanner,
                    new SubmittedMimeReader(), TimeProvider.System, x.GetService<OutgoingContentCheck>()),
                new PrincipalConnections(options.MaximumConnectionsPerPrincipal),
                new SemaphoreSlim(options.MaximumConcurrentMessages),
                new UploadBudget(options.MaximumUploadBytes, options.MaximumUploadBytesPerPrincipal));
            // One count for both ports.
            var limiter = new ConnectionLimiter(options.Limits, TimeProvider.System);
            TcpListenerService Listener(bool implicitTls)
            {
                var session = new SmtpSession(Profile(options, implicitTls), null, certificates,
                    x.GetService<TimeProvider>() ?? TimeProvider.System, logger, authentication);
                return new(new(options.ListenAddress, implicitTls ? options.ImplicitTlsPort : options.Port)
                {
                    Limiter = limiter, Proxy = options.Proxy, Drain = options.Drain,
                    // Nothing can be said before the TLS handshake: an over-limit connection is only closed.
                    Busy = implicitTls ? [] : new SmtpReply(421, "4.7.0", "Too busy, try again later").ToBytes()
                }, session.RunAsync, TimeProvider.System, logger);
            }
            return new SubmissionListeners(Listener(false), Listener(true));
        });
        services.AddHostedService(x => x.GetRequiredService<SubmissionListeners>());
        services.Configure<HostOptions>(x => x.ShutdownTimeout = options.Drain + TimeSpan.FromSeconds(30));
    }

    private static async Task<bool> ReadyAsync(IServiceProvider services, SubmissionOptions options, CancellationToken ct)
    {
        if (!options.Enabled) return false;
        var listeners = services.GetRequiredService<SubmissionListeners>();
        if (!listeners.StartTls.Accepting || !listeners.ImplicitTls.Accepting || options.RequireCertificate &&
            services.GetRequiredService<ICertificateSource>().Select(CertificateUsage.Submission, options.HostName) is null)
            return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // Nobody: both roles only have to answer.
            await services.GetRequiredService<PostgresMailCredentialStore>()
                .CurrentAsync(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "ready@ready.invalid"), deadline.Token);
            await services.GetRequiredService<PostgresSubmissionStore>()
                .CheckAsync(Guid.NewGuid(), Guid.NewGuid(), "ready@ready.invalid", [], deadline.Token);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private sealed class Startup(SubmissionOptions options, PostgresMailCredentialStore credentials,
        PostgresSubmissionStore submissions, ICertificateSource certificates) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await credentials.ValidateAsync(cancellationToken);
            await submissions.ValidateAsync(cancellationToken);
            if (options.RequireCertificate && certificates.Select(CertificateUsage.Submission, options.HostName) is null)
                throw new InvalidOperationException(
                    "Outside Development and Testing submission needs a certificate for usage Submission: see Certificates:Hosts.");
            if (!Directory.Exists(options.BufferDirectory))
                throw new InvalidOperationException("Submission:BufferDirectory does not exist.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
