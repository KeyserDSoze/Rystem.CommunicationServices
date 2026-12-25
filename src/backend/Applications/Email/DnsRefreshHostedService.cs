using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public sealed class DnsRefreshHostedService(IConfiguration configuration, IServiceProvider services,
    ILogger<DnsRefreshHostedService> logger) : BackgroundService
{
    private DomainRefreshService? refresh;
    private DkimRefreshService? dkimRefresh;
    private ReadinessRefreshService? readiness;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!EmailWorkerDefaults.Enabled(configuration, EmailWorkerDefaults.DnsRefresh))
        {
            if (EmailWorkerDefaults.OnByDefault(configuration))
                logger.LogWarning("DNS refresh is disabled by EmailDns:RefreshEnabled: domain and DKIM proofs expire after 24 hours and sending stops.");
            return;
        }
        if (!configuration.GetValue("Administration:Enabled", true))
            throw new InvalidOperationException("DNS refresh requires initialized administration.");
        EmailWorkerDefaults.RequireConnection(configuration, "PostgresDnsWorker", EmailWorkerDefaults.DnsRefresh);
        var store = services.GetRequiredService<PostgresDnsRefreshStore>();
        await store.ValidateAsync(services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<TenantDatabase>(), cancellationToken);
        refresh = new DomainRefreshService(store, services.GetRequiredService<IDomainDns>(),
            services.GetRequiredService<Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy>());
        // Claims nothing until direct delivery is set up and an organization is allowed to use it.
        readiness = new ReadinessRefreshService(store, services.GetRequiredService<SenderReadinessService>());
        if (RefreshDkimPublication(configuration))
            dkimRefresh = new DkimRefreshService(store, services.GetRequiredService<IDomainDns>(),
                services.GetRequiredService<Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy>());
        else if (EmailWorkerDefaults.OnByDefault(configuration))
            logger.LogWarning("DKIM publication refresh is disabled by EmailDns:RefreshDkim: publication proofs expire after 24 hours and signing stops.");
        await base.StartAsync(cancellationToken);
    }

    // Publication refresh only consumes public key data. Never resolve a
    // private-key generator or wrapping secret in this worker.
    public static bool RefreshDkimPublication(IConfiguration configuration) =>
        configuration.GetValue<bool?>("EmailDns:RefreshDkim") ??
        (configuration.GetValue<bool>("EmailDkim:Enabled") || EmailWorkerDefaults.OnByDefault(configuration));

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
                var readinessWorked = await readiness!.RunOnceAsync(stoppingToken);
                var worked = domainWorked || dkimWorked || readinessWorked;
                cycle.Complete(worked?WorkerOutcome.Worked:WorkerOutcome.Idle);
                if (worked) delay = TimeSpan.FromSeconds(1);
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
