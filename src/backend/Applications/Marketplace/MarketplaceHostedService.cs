using Rystem.CommunicationServices.Business.Marketplace;

namespace Rystem.CommunicationServices.Applications.Marketplace;

/// <summary>Confirms purchases, reads statuses, reports usage and reads what it costs. Claims are leases, so every replica of the profile
/// runs it. Usage is flushed every two seconds and once more when the host stops.</summary>
public sealed class MarketplaceHostedService(IServiceProvider services, IConfiguration configuration,
    ILogger<MarketplaceHostedService> logger) : BackgroundService
{
    // A step that has started is finished when the host stops: a cancelled report would stay leased.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);
    // What one turn of a loop does at most, so that a stop is never far.
    private const int PerTurn = 100;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1), Flush = TimeSpan.FromSeconds(2),
        Paused = TimeSpan.FromSeconds(10), Purge = TimeSpan.FromHours(1), StopFlush = TimeSpan.FromSeconds(10);

    private readonly object stopping = new();
    private Task? flush;

    private bool Runs => MarketplaceRoles.Read(configuration).Workers;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Runs) return;
        var cycles = services.GetRequiredService<MarketplaceCycles>();
        using var work = new CancellationTokenSource();
        await using var stop = stoppingToken.Register(() => work.CancelAfter(Grace));
        await Task.WhenAll(
            LoopAsync("confirm", () => DrainAsync(cycles.ConfirmAsync, stoppingToken, work.Token), stoppingToken),
            LoopAsync("status", () => DrainAsync(cycles.ReconcileAsync, stoppingToken, work.Token), stoppingToken),
            LoopAsync("usage", () => ReportAsync(cycles, stoppingToken, work.Token), stoppingToken),
            LoopAsync("cost", () => DrainAsync(cycles.ReadUsageAsync, stoppingToken, work.Token), stoppingToken),
            LoopAsync("purge", async () => { await cycles.PurgeAsync(work.Token); return Purge; }, stoppingToken));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!Runs) return;
        // A second stop waits for the same flush: whoever called it may dispose the host as soon as it returns.
        Task running;
        lock (stopping) running = flush ??= FlushAsync(cancellationToken);
        await running;
    }

    private async Task FlushAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(StopFlush);
        try { await ReportAsync(services.GetRequiredService<MarketplaceCycles>(), deadline.Token, deadline.Token); }
        catch (Exception ex) { logger.LogWarning("Usage was not flushed at stop ({Failure}); it is kept.", ex.GetType().Name); }
    }

    private static async Task<TimeSpan> DrainAsync(Func<CancellationToken, Task<bool>> step, CancellationToken stop,
        CancellationToken ct)
    {
        for (var i = 0; i < PerTurn && !stop.IsCancellationRequested; i++)
            if (!await step(ct)) break;
        return Tick;
    }

    private async Task<TimeSpan> ReportAsync(MarketplaceCycles cycles, CancellationToken stop, CancellationToken ct)
    {
        for (var i = 0; i < PerTurn && !stop.IsCancellationRequested; i++)
        {
            var outcome = await cycles.ReportAsync(ct);
            if (outcome is null) break;
            if (outcome != ReportOutcome.Reported)
            {
                logger.LogWarning("Usage was not reported to the hub ({Outcome}); it is kept and sent again.", outcome);
                if (outcome == ReportOutcome.Throttled) return Paused;
            }
        }
        return Flush;
    }

    private async Task LoopAsync(string name, Func<Task<TimeSpan>> turn, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = Paused;
            try { wait = await turn(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("The marketplace {Job} job failed ({Failure}).", name, ex.GetType().Name); }
            try { await Task.Delay(wait, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
