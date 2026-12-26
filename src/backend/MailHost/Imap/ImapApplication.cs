using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Rystem.CommunicationServices.MailHost.Hosting;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>The imap role (009): an implicit TLS listener and a private health port, over two restricted database
/// roles, object storage and the scanner.</summary>
public static class ImapApplication
{
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        // A wrong setting stops the process before anything listens.
        var options = ImapOptions.Read(builder.Configuration, builder.Environment);
        builder.WebHost.ConfigureKestrel(x => x.ListenAnyIP(options.HealthPort));
        if (options.Enabled) Add(builder, options);
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", async (IServiceProvider services, CancellationToken ct) =>
            await ReadyAsync(services, options, ct) ? Results.Ok() : Results.StatusCode(503));
        if (options.Enabled) app.MapConnectionMetrics(services => services.GetRequiredService<TcpListenerService>().Connections);
        return app;
    }

    private static void Add(WebApplicationBuilder builder, ImapOptions options)
    {
        var configuration = builder.Configuration;
        var managed = MailDatabase.Managed(configuration);
        string Connection(string name) => configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Imap:Enabled needs ConnectionStrings:{name}.");
        var auth = Connection("PostgresMailAuth");
        var access = Connection("PostgresMailAccess");
        var content = ContentStorageConfiguration.Create(configuration, builder.Environment.IsProduction())
            ?? throw new InvalidOperationException("Imap:Enabled needs ContentStorage:Mode.");
        // Without a scanner, organizations that require one cannot append.
        var scanner = ContentScannerConfiguration.Create(configuration);
        var credentials = MailDatabase.Create(configuration, "PostgresMailAuth", auth);
        var mailboxes = MailDatabase.Create(configuration, "PostgresMailAccess", access);
        // With tokens, the listening connection authenticates like the others.
        var listening = managed ? MailDatabase.Create(configuration, "PostgresMailAccess",
            new NpgsqlConnectionStringBuilder(access) { Pooling = false, KeepAlive = 30 }.ConnectionString) : null;
        var services = builder.Services;
        services.AddCertificateSource(configuration);
        services.AddSingleton(_ => new PostgresMailCredentialStore(credentials));
        services.AddTokenAuthentication(configuration);
        services.AddSingleton(_ => new PostgresMailboxStore(mailboxes, content, scanner));
        services.AddSingleton<IMailboxStore>(x => x.GetRequiredService<PostgresMailboxStore>());
        services.AddSingleton(x =>
        {
            var logger = x.GetRequiredService<ILogger<PostgresMailboxNotifications>>();
            return listening is not null ? new PostgresMailboxNotifications(listening, logger)
                : new PostgresMailboxNotifications(access, logger);
        });
        services.AddSingleton<IMailboxNotifications>(x => x.GetRequiredService<PostgresMailboxNotifications>());
        // Before the listener: nothing is accepted until the process has shown that it can do its work safely.
        services.AddHostedService(x => new Startup(options, x.GetRequiredService<PostgresMailCredentialStore>(),
            x.GetRequiredService<PostgresMailboxStore>(), x.GetRequiredService<ICertificateSource>()));
        services.AddHostedService(x => x.GetRequiredService<PostgresMailboxNotifications>());
        services.AddSingleton(x =>
        {
            var logger = x.GetRequiredService<ILoggerFactory>().CreateLogger<ImapServer>();
            var server = new ImapServer(options, x.GetRequiredService<IMailAuthenticator>(), x.GetRequiredService<IMailboxStore>(),
                x.GetRequiredService<IMailboxNotifications>(), x.GetRequiredService<ICertificateSource>(),
                x.GetService<TimeProvider>() ?? TimeProvider.System, logger);
            // TLS comes first: an over-limit connection is closed without a word.
            return new TcpListenerService(new(options.ListenAddress, options.Port)
            {
                Limits = options.Limits, Proxy = options.Proxy, Drain = options.Drain
            }, server.RunAsync, TimeProvider.System, logger);
        });
        services.AddHostedService(x => x.GetRequiredService<TcpListenerService>());
        services.Configure<HostOptions>(x => x.ShutdownTimeout = options.Drain + TimeSpan.FromSeconds(30));
    }

    private static async Task<bool> ReadyAsync(IServiceProvider services, ImapOptions options, CancellationToken ct)
    {
        if (!options.Enabled || !services.GetRequiredService<TcpListenerService>().Accepting || options.RequireCertificate &&
            services.GetRequiredService<ICertificateSource>().Select(CertificateUsage.Imap, options.HostName) is null)
            return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // Nobody: both roles only have to answer.
            await services.GetRequiredService<PostgresMailCredentialStore>()
                .CurrentAsync(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "ready@ready.invalid"), deadline.Token);
            await services.GetRequiredService<IMailboxStore>().ListAsync(Guid.NewGuid(), Guid.NewGuid(), deadline.Token);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private sealed class Startup(ImapOptions options, PostgresMailCredentialStore credentials, PostgresMailboxStore mailboxes,
        ICertificateSource certificates) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await credentials.ValidateAsync(cancellationToken);
            await mailboxes.ValidateAsync(cancellationToken);
            if (options.RequireCertificate && certificates.Select(CertificateUsage.Imap, options.HostName) is null)
                throw new InvalidOperationException(
                    "Outside Development and Testing the IMAP server needs a certificate for usage Imap: see Certificates:Hosts.");
            if (!Directory.Exists(options.BufferDirectory))
                throw new InvalidOperationException("Imap:BufferDirectory does not exist.");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
