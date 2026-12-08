namespace Rystem.CommunicationServices.Business.Email;

// Fixed work budget per cycle. A zero result can also mean competing maintenance holds the locks.
public sealed class OutboxRetentionService(IOutboxRetentionStore store)
{
    public const int MaximumBatches = 10;
    public const int MaximumBatchSize = 100;
    public static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(30);

    public async Task<OutboxRetentionResult> RunCycleAsync(CancellationToken ct)
    {
        var purged=0;
        var deleted=0;
        for(var i=0;i<MaximumBatches;i++)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(BatchTimeout);
            var batch=await store.RunBatchAsync(timeout.Token);
            if (batch.Purged<0 || batch.Deleted<0 || batch.Purged>MaximumBatchSize ||
                batch.Deleted>MaximumBatchSize-batch.Purged)
                throw new InvalidOperationException("Invalid outbox retention batch result.");
            purged+=batch.Purged;
            deleted+=batch.Deleted;
            if(batch.Purged+batch.Deleted==0) break;
        }
        return new(purged,deleted);
    }
}
