namespace Rystem.CommunicationServices.Business.Email;

public sealed record OutboxRetentionResult(int Purged,int Deleted);
public interface IOutboxRetentionStore
{
    Task<OutboxRetentionResult> RunBatchAsync(CancellationToken ct);
}
