using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Dns;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Applies submitted DNS operations and, when none waits, compares published records, on the restricted
/// provisioning login.</summary>
public sealed class DnsProvisioningHostedService(IConfiguration configuration, IHostEnvironment environment,
    DnsProvisioningSettings settings, IServiceProvider services, ILogger<DnsProvisioningHostedService> logger) : BackgroundService
{
    public const string Connection = "PostgresDnsProvisioning";
    private DnsOperationService? operations;
    private DnsDriftService? drift;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!settings.Any || !configuration.GetValue("Administration:Enabled", true)) return;
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(Connection)) &&
            (environment.IsDevelopment() || environment.IsEnvironment("Testing")))
        {
            logger.LogWarning("DNS operations stay pending: ConnectionStrings:PostgresDnsProvisioning is not set.");
            return;
        }
        EmailWorkerDefaults.RequireConnection(configuration, Connection, DnsProvisioningConfiguration.Enabled);
        var queue = services.GetRequiredService<PostgresDnsOperationQueue>();
        await queue.ValidateAsync(services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<TenantDatabase>(),
            cancellationToken);
        operations = services.GetRequiredService<DnsOperationService>();
        drift = services.GetRequiredService<DnsDriftService>();
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (operations is null) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            // An administrator is waiting for the result.
            var delay = TimeSpan.FromSeconds(2);
            try
            {
                if (await operations.RunOnceAsync(stoppingToken) || await drift!.RunOnceAsync(stoppingToken))
                    delay = TimeSpan.FromMilliseconds(200);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                // Do not log names, values, credentials or provider answers; an expired lease is reconciled.
                logger.LogWarning("A DNS provisioning cycle failed; lease recovery will reconcile it.");
                delay = TimeSpan.FromSeconds(30);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
