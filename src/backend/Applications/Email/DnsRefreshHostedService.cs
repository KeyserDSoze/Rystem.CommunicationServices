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
        if (configuration.GetValue<bool>("EmailDkim:Enabled"))
            dkimRefresh = new DkimRefreshService(store, services.GetRequiredService<IDomainDns>(),
                services.GetRequiredService<Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy>());
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (refresh is null) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(30);
            try
            {
                var domainWorked = await refresh.RunOnceAsync(stoppingToken);
                var dkimWorked = dkimRefresh is not null && await dkimRefresh.RunOnceAsync(stoppingToken);
                if (domainWorked || dkimWorked) delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                // Do not log DNS names, challenge values, connection strings or SQL parameters.
                logger.LogWarning("Periodic DNS refresh failed; lease recovery will retry.");
            }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
