using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Removes stored attachment content nothing needs any more (001-FR-018). On wherever its restricted database
/// login is configured, also while attachments themselves are turned off, so that a rollback leaves nothing behind.</summary>
public sealed class ContentRetentionHostedService(IConfiguration configuration, IHostEnvironment environment,
    IServiceProvider services, ILogger<ContentRetentionHostedService> logger) : BackgroundService
{
    public const string Connection = "PostgresContentRetention";
    public static readonly TimeSpan CycleDelay = TimeSpan.FromMinutes(1);
    private ContentRetentionService? retention;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(Connection))) return;
        if (!configuration.GetValue("Administration:Enabled", true))
            throw new InvalidOperationException("Content retention requires initialized administration.");
        var content = ContentStorageConfiguration.CreateDeleter(configuration, environment.IsProduction())
            ?? throw new InvalidOperationException("Content retention needs ContentStorage:Mode.");
        var store = services.GetRequiredService<PostgresContentRetentionStore>();
        await store.ValidateAsync(services.GetRequiredService<NpgsqlDataSource>(),
            services.GetRequiredService<TenantDatabase>(), cancellationToken);
        retention = new(store, content);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (retention is null) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await retention.RunCycleAsync(stoppingToken);
                if (result.Deleted > 0 || result.Failed > 0)
                    logger.LogInformation("Content retention removed {Deleted} objects; {Failed} are kept for a retry.",
                        result.Deleted, result.Failed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                // Claims lapse, so the next cycle resumes. No exception object or parameter is logged.
                logger.LogWarning("Content retention cycle failed; it is retried on the next cycle.");
            }
            try { await Task.Delay(CycleDelay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
