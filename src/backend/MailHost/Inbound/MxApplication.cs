using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Smtp;

namespace Rystem.CommunicationServices.MailHost.Inbound;

/// <summary>The mx role (004): an SMTP listener on its own port and a private health port. FeedbackOnly composes only
/// what bounce intake needs: no mailbox, object storage or scanner (004-FR-037, FR-042). Full adds them.</summary>
public static class MxApplication
{
    /// <summary>Reports are small and their senders do not pause: what one client can hold, and for how long, is
    /// kept low.</summary>
    public static SmtpProfile Profile(string hostName, string bufferDirectory) =>
        new(hostName, CertificateUsage.Mx, 10 * 1024 * 1024, 1)
        {
            BufferDirectory = bufferDirectory, MemoryBufferBytes = 128 * 1024, DataTimeout = TimeSpan.FromSeconds(60),
            DataDeadline = TimeSpan.FromMinutes(5), SessionLifetime = TimeSpan.FromMinutes(10), MaximumIdleCommands = 20
        };

    public static SmtpProfile FullProfile(string hostName, string bufferDirectory, long maximumMessageBytes) =>
        new(hostName, CertificateUsage.Mx, maximumMessageBytes, 100) { BufferDirectory = bufferDirectory };

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        // A wrong setting stops the process before anything listens.
        var options = MxOptions.Read(builder.Configuration, builder.Environment);
        builder.WebHost.ConfigureKestrel(x => x.ListenAnyIP(options.HealthPort));
        if (options.Enabled) Add(builder, options);
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", async (IServiceProvider services, CancellationToken ct) =>
            await ReadyAsync(services, options, ct) ? Results.Ok() : Results.StatusCode(503));
        if (options.Enabled) app.MapConnectionMetrics(services => services.GetRequiredService<TcpListenerService>().Connections);
        return app;
    }

    private static void Add(WebApplicationBuilder builder, MxOptions options)
    {
        var configuration = builder.Configuration;
        _ = MailDatabase.Managed(configuration);
        var database = configuration.GetConnectionString("PostgresMx") is { Length: > 0 } value
            ? value : throw new InvalidOperationException("Mx:Enabled needs ConnectionStrings:PostgresMx.");
        // Created here so that a wrong database setting stops the process before anything is composed.
        var returnPaths = MailDatabase.Create(configuration, "PostgresMx", database);
        var services = builder.Services;
        services.AddCertificateSource(configuration);
        var full = options.Mode == MxMode.Full;
        services.AddSingleton(_ => new PostgresReturnPathStore(returnPaths, full));
        services.AddSingleton<IReturnPathStore>(x => x.GetRequiredService<PostgresReturnPathStore>());
        services.AddSingleton<IDeliveryReportReader, InternetDeliveryReportReader>();
        AddComplaints(builder);
        services.AddSingleton<IFeedbackReportHandler, FeedbackReportService>();
        if (full) AddMailboxes(builder, options, database);
        else services.AddSingleton<IInboundMailHandler, FeedbackMailHandler>();
        // Before the listener: nothing is accepted until the process has shown that it can do its work safely.
        services.AddHostedService(x => new Startup(options, x.GetRequiredService<PostgresReturnPathStore>(),
            x.GetRequiredService<ICertificateSource>(), x.GetService<IDnsLookup>() is not null,
            x.GetRequiredService<ILoggerFactory>().CreateLogger<ComplaintTelemetry>()));
        services.AddSingleton(x =>
        {
            var logger = x.GetRequiredService<ILoggerFactory>().CreateLogger<SmtpSession>();
            var session = new SmtpSession(full
                    ? FullProfile(options.HostName, options.BufferDirectory, options.MaximumMessageBytes)
                    : Profile(options.HostName, options.BufferDirectory),
                x.GetRequiredService<IInboundMailHandler>(), x.GetRequiredService<ICertificateSource>(),
                TimeProvider.System, logger);
            return new TcpListenerService(new(options.ListenAddress, options.Port)
            {
                Limits = options.Limits, Proxy = options.Proxy, Drain = options.Drain,
                Busy = new SmtpReply(421, "4.7.0", "Too busy, try again later").ToBytes()
            }, session.RunAsync, TimeProvider.System, logger);
        });
        services.AddHostedService(x => x.GetRequiredService<TcpListenerService>());
        services.Configure<HostOptions>(x => x.ShutdownTimeout = options.Drain + TimeSpan.FromSeconds(30));
    }

    private static void AddMailboxes(WebApplicationBuilder builder, MxOptions options, string database)
    {
        var configuration = builder.Configuration;
        var environment = builder.Environment;
        var content = ContentStorageConfiguration.Create(configuration, environment.IsProduction())
            ?? throw new InvalidOperationException("Mx:Mode Full needs ContentStorage:Mode.");
        // Without a scanner an organization that requires one is refused until it has one.
        var scanner = ContentScannerConfiguration.Create(configuration);
        var testing = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var policy = new DomainAdmissionPolicy();
        policy.ValidateSnapshot();
        var inbound = MailDatabase.Create(configuration, "PostgresMx", database);
        var services = builder.Services;
        services.TryAddSingleton<IDnsLookup>(_ => Dns(configuration, testing));
        services.AddSingleton(_ => new PostgresInboundStore(inbound));
        services.AddSingleton<IInboundMailHandler>(x => new MailboxMailHandler(x.GetRequiredService<IFeedbackReportHandler>(),
            x.GetRequiredService<PostgresInboundStore>(), content, scanner,
            new MimeKitSenderAuthentication(x.GetRequiredService<IDnsLookup>(), policy),
            new DnsBlockList(x.GetRequiredService<IDnsLookup>(), options.BlockLists),
            new(options.HostName, options.PostmasterAddress ?? "postmaster@" + options.HostName), TimeProvider.System));
    }

    private static DnsDomainResolver Dns(IConfiguration configuration, bool allowSystemResolver) =>
        DnsResolverConfiguration.Create(configuration["EmailDns:ResolverAddress"],
            configuration.GetValue("EmailDns:ResolverPort", 53), configuration.GetValue<bool>("EmailDns:RequireAuthenticatedData"),
            allowSystemResolver);

    /// <summary>Complaint reports (002-FR-052) need the DNS for the providers' keys. Without a resolver the listener
    /// still takes delivery reports, and asks for signed complaints again later.</summary>
    private static void AddComplaints(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var testing = builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing");
        var services = builder.Services;
        if (testing || !string.IsNullOrWhiteSpace(configuration["EmailDns:ResolverAddress"]))
            services.TryAddSingleton<IDnsLookup>(_ => Dns(configuration, testing));
        services.AddSingleton<IComplaintStore>(x => x.GetRequiredService<PostgresReturnPathStore>());
        services.AddSingleton<IAbuseReportReader, MimeKitAbuseReportReader>();
        services.AddSingleton<IFeedbackSignatureVerifier>(x =>
            new MimeKitFeedbackSignatures(x.GetService<IDnsLookup>(), TimeProvider.System));
        services.AddSingleton<IComplaintObserver, ComplaintTelemetry>();
        services.AddSingleton<ComplaintService>();
    }

    private static async Task<bool> ReadyAsync(IServiceProvider services, MxOptions options, CancellationToken ct)
    {
        if (!options.Enabled || !services.GetRequiredService<TcpListenerService>().Accepting || options.RequireCertificate &&
            services.GetRequiredService<ICertificateSource>().Select(CertificateUsage.Mx, options.HostName) is null)
            return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await services.GetRequiredService<IReturnPathStore>().AcceptsHostAsync("ready.invalid", deadline.Token);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private sealed class Startup(MxOptions options, PostgresReturnPathStore store, ICertificateSource certificates,
        bool resolves, ILogger log) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await store.ValidateAsync(cancellationToken);
            if (options.RequireCertificate && certificates.Select(CertificateUsage.Mx, options.HostName) is null)
                throw new InvalidOperationException(
                    "Outside Development and Testing the MX needs a certificate for usage Mx: see Certificates:Hosts.");
            if (!Directory.Exists(options.BufferDirectory))
                throw new InvalidOperationException("Mx:BufferDirectory does not exist.");
            if (!resolves && (await store.ReadPolicyAsync(cancellationToken)).Providers.Count > 0)
                log.LogWarning("Spam complaint reports are deferred: set EmailDns:ResolverAddress so that the signatures of " +
                    "the listed feedback providers can be checked.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
