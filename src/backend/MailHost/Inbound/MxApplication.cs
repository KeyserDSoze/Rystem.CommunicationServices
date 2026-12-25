using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Smtp;

namespace Rystem.CommunicationServices.MailHost.Inbound;

/// <summary>The mx role (004): an SMTP listener on its own port and a private health port. It composes only what
/// bounce intake needs: no mailbox, object storage or scanner (004-FR-037, FR-042).</summary>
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
        return app;
    }

    private static void Add(WebApplicationBuilder builder, MxOptions options)
    {
        var configuration = builder.Configuration;
        if (configuration["DatabaseAuthentication:Mode"] is not (null or "Password"))
            throw new InvalidOperationException("An MX host supports password database authentication only.");
        var database = configuration.GetConnectionString("PostgresMx") is { Length: > 0 } value
            ? value : throw new InvalidOperationException("Mx:Enabled needs ConnectionStrings:PostgresMx.");
        var services = builder.Services;
        services.AddCertificateSource(configuration);
        services.AddSingleton(_ => new PostgresReturnPathStore(database));
        services.AddSingleton<IReturnPathStore>(x => x.GetRequiredService<PostgresReturnPathStore>());
        services.AddSingleton<IDeliveryReportReader, InternetDeliveryReportReader>();
        services.AddSingleton<IFeedbackReportHandler, FeedbackReportService>();
        services.AddSingleton<IInboundMailHandler, FeedbackMailHandler>();
        // Before the listener: nothing is accepted until the process has shown that it can do its work safely.
        services.AddHostedService(x => new Startup(options, x.GetRequiredService<PostgresReturnPathStore>(),
            x.GetRequiredService<ICertificateSource>()));
        services.AddSingleton(x =>
        {
            var logger = x.GetRequiredService<ILoggerFactory>().CreateLogger<SmtpSession>();
            var session = new SmtpSession(Profile(options.HostName, options.BufferDirectory),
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

    private sealed class Startup(MxOptions options, PostgresReturnPathStore store, ICertificateSource certificates)
        : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await store.ValidateAsync(cancellationToken);
            if (options.RequireCertificate && certificates.Select(CertificateUsage.Mx, options.HostName) is null)
                throw new InvalidOperationException(
                    "Outside Development and Testing the MX needs a certificate for usage Mx: see Certificates:Hosts.");
            if (!Directory.Exists(options.BufferDirectory))
                throw new InvalidOperationException("Mx:BufferDirectory does not exist.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
