using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Sends due webhooks (MailEvents:WebhookDispatchEnabled). Claims are leases, so any number of replicas
/// run it. Each delivery has a task of its own, so a receiver that is slow holds up only its own places.</summary>
public sealed class WebhookDispatchHostedService(IConfiguration configuration, IServiceProvider services,
    IHostEnvironment environment, ILogger<WebhookDispatchHostedService> logger) : BackgroundService
{
    /// <summary>Requests one process has on their way at once.</summary>
    public const int InFlight = 32;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1), Grace = TimeSpan.FromSeconds(15);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!WebhookConfiguration.Dispatches(configuration)) return;
        if (!configuration.GetValue("Administration:Enabled", true))
            throw new InvalidOperationException("Webhook dispatch requires initialized administration.");
        EmailWorkerDefaults.RequireConnection(configuration, WebhookConfiguration.Connection,
            WebhookConfiguration.DispatchEnabled);
        // A key or a lab setting that cannot be used stops the host here, not at the first delivery.
        _ = services.GetRequiredService<WebhookDispatchService>();
        // As the other restricted roles: development and tests may use one role for everything.
        if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            await services.GetRequiredService<PostgresWebhookDeliveryStore>().ValidateAsync(
                services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<TenantDatabase>(), cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var dispatcher = services.GetRequiredService<WebhookDispatchService>();
        var telemetry = services.GetRequiredService<WorkerTelemetry>();
        // What is on its way is finished when the host stops, within a bound.
        using var work = new CancellationTokenSource();
        await using var stop = stoppingToken.Register(() => work.CancelAfter(Grace));
        var running = new HashSet<Task>();
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            running.RemoveWhere(x => x.IsCompleted);
            var cycle = telemetry.Start(EmailWorker.Webhooks);
            try
            {
                var claimed = running.Count < InFlight
                    ? await dispatcher.ClaimAsync(InFlight - running.Count, stoppingToken) : [];
                foreach (var one in claimed) running.Add(DeliverAsync(dispatcher, one, telemetry, work.Token));
                cycle.Complete(claimed.Count > 0 ? WorkerOutcome.Worked : WorkerOutcome.Idle);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                cycle.Complete(WorkerOutcome.Stopped);
                break;
            }
            catch (Exception)
            {
                // Never log exception objects, connection strings, SQL parameters or destinations.
                logger.LogWarning("Webhook dispatch cycle failed; it is tried again.");
            }
            finally { cycle.Dispose(); }
            // A finished delivery frees a place of its endpoint, so look again at once.
            var pause = Task.Delay(Tick, stoppingToken);
            await Task.WhenAny(running.Count > 0 ? [pause, .. running] : [pause]);
        }
        await Task.WhenAll(running);
    }

    private async Task DeliverAsync(WebhookDispatchService dispatcher, ClaimedWebhook claimed, WorkerTelemetry telemetry,
        CancellationToken ct)
    {
        try
        {
            var result = await dispatcher.DeliverAsync(claimed, ct);
            telemetry.Attempted(result);
            if (result == WebhookAttemptResult.Disabled)
                logger.LogWarning("A webhook endpoint of organization {Organization} was disabled automatically.", claimed.TenantId);
            else if (result == WebhookAttemptResult.Postponed)
                logger.LogWarning("A webhook signing secret cannot be read with the configured key; the delivery waits.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("A webhook delivery was not recorded ({Failure}); its lease runs out and it is sent again.",
                ex.GetType().Name);
        }
    }
}
