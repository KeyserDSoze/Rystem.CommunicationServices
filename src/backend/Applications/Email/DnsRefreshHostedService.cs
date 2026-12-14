using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public sealed class DnsRefreshHostedService(IConfiguration configuration, IServiceProvider services,
    ILogger<DnsRefreshHostedService> logger) : BackgroundService
{
    private DomainRefreshService? refresh;
    private DkimRefreshService? dkimRefresh;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("EmailDns:RefreshEnabled")) return;
        if (!configuration.GetValue("Administration:Enabled", true))
            throw new InvalidOperationException("DNS refresh requires initialized administration.");
        var store = services.GetRequiredService<PostgresDnsRefreshStore>();
        await store.ValidateAsync(services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<TenantDatabase>(), cancellationToken);
        refresh = new DomainRefreshService(store, services.GetRequiredService<IDomainDns>(),
            services.GetRequiredService<Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy>());
        if (RefreshDkimPublication(configuration))
            dkimRefresh = new DkimRefreshService(store, services.GetRequiredService<IDomainDns>(),
                services.GetRequiredService<Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy>());
        await base.StartAsync(cancellationToken);
    }

    // Publication refresh only consumes public key data. Never resolve a
    // private-key generator or wrapping secret in this worker.
    public static bool RefreshDkimPublication(IConfiguration configuration) =>
        configuration.GetValue<bool?>("EmailDns:RefreshDkim") ??
        configuration.GetValue<bool>("EmailDkim:Enabled");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (refresh is null) return;
        var telemetry=services.GetRequiredService<WorkerTelemetry>();
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(30);
            var cycle=telemetry.Start(EmailWorker.DnsRefresh);
            try
            {
                var domainWorked = await refresh.RunOnceAsync(stoppingToken);
                var dkimWorked = dkimRefresh is not null && await dkimRefresh.RunOnceAsync(stoppingToken);
                cycle.Complete(domainWorked || dkimWorked?WorkerOutcome.Worked:WorkerOutcome.Idle);
                if (domainWorked || dkimWorked) delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { cycle.Complete(WorkerOutcome.Stopped); break; }
            catch (Exception)
            {
                // Do not log DNS names, challenge values, connection strings or SQL parameters.
                logger.LogWarning("Periodic DNS refresh failed; lease recovery will retry.");
            }
            finally { cycle.Dispose(); }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
