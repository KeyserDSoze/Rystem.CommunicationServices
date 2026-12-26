using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>Retention and removal of unreferenced content (008-US-05). A wrong setting or role stops the host.</summary>
public sealed class MailMaintenanceHostedService(IConfiguration configuration, IHostEnvironment environment,
    ILogger<MailMaintenanceHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private PostgresMailMaintenanceStore? store;
    private MailMaintenanceService? service;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (configuration.GetValue<bool>(MailConfiguration.MaintenanceEnabled))
        {
            var database = configuration.GetConnectionString("PostgresMailMaintenance") is { Length: > 0 } value
                ? value : throw new InvalidOperationException("Mail:MaintenanceEnabled needs ConnectionStrings:PostgresMailMaintenance.");
            var content = ContentStorageConfiguration.Create(configuration, environment.IsProduction())
                ?? throw new InvalidOperationException("Mail:MaintenanceEnabled needs ContentStorage:Mode.");
            database = DatabasePools.Bounded(configuration, "PostgresMailMaintenance", database);
            store = new(configuration["DatabaseAuthentication:Mode"] switch
            {
                null or "Password" => NpgsqlDataSource.Create(database),
                "AzureManagedIdentity" => AzurePostgresAuthentication.Create(configuration, "PostgresMailMaintenance", database),
                _ => throw new InvalidOperationException("Unsupported database authentication mode.")
            });
            await store.ValidateAsync(cancellationToken);
            service = new(store, content);
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (service is null) return;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var (entries, objects) = await service.RunAsync(stoppingToken);
                if (entries + objects > 0) logger.LogInformation("Mail maintenance removed {Entries} entries and {Objects} objects.", entries, objects);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Mail maintenance failed: {Error}.", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public override void Dispose()
    {
        store?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose();
    }
}
