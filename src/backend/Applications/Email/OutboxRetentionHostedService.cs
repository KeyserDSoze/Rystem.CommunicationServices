using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public sealed class OutboxRetentionHostedService(IConfiguration configuration,IServiceProvider services,
    ILogger<OutboxRetentionHostedService> logger) : BackgroundService
{
    private OutboxRetentionService? retention;
    public static readonly TimeSpan CycleDelay=TimeSpan.FromMinutes(1);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!EmailWorkerDefaults.Enabled(configuration,EmailWorkerDefaults.Retention))
        {
            if (EmailWorkerDefaults.OnByDefault(configuration))
                logger.LogWarning("Outbox retention is disabled by EmailOutbox:RetentionEnabled: message content and history are not erased.");
            return;
        }
        if (!configuration.GetValue("Administration:Enabled",true))
            throw new InvalidOperationException("Outbox retention requires initialized administration.");
        EmailWorkerDefaults.RequireConnection(configuration,"PostgresOutboxRetention",EmailWorkerDefaults.Retention);
        var store=services.GetRequiredService<PostgresOutboxRetentionStore>();
        await store.ValidateAsync(services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<TenantDatabase>(),cancellationToken);
        retention=new OutboxRetentionService(store);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (retention is null) return;
        var telemetry=services.GetRequiredService<WorkerTelemetry>();
        while (!stoppingToken.IsCancellationRequested)
        {
            var cycle=telemetry.Start(EmailWorker.Retention);
            try
            {
                var result=await retention.RunCycleAsync(stoppingToken);
                cycle.Complete(result.Purged+result.Deleted>0?WorkerOutcome.Worked:WorkerOutcome.Idle);
                if (result.Purged+result.Deleted>0)
                    logger.LogInformation("Outbox retention cycle purged {Purged} and deleted {Deleted} messages.",result.Purged,result.Deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { cycle.Complete(WorkerOutcome.Stopped); break; }
            catch (Exception)
            {
                // Earlier batches may have committed; the next cycle safely resumes from database state.
                // Never log exception objects, connection strings, SQL parameters or message data.
                logger.LogWarning("Outbox retention cycle failed; maintenance will retry on the next cycle.");
            }
            finally { cycle.Dispose(); }
            try { await Task.Delay(CycleDelay,stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
