using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Business.Email;

public interface IContentRetentionStore
{
    /// <summary>Content nothing needs any more, claimed for a while.</summary>
    Task<IReadOnlyList<ContentKey>> ClaimAsync(int batch, CancellationToken ct);

    /// <summary>The object is gone.</summary>
    Task ConfirmAsync(ContentKey key, CancellationToken ct);
}

public sealed record ContentRetentionResult(int Deleted, int Failed);

/// <summary>Deletes the object before the record says so, so that no listing of the store is ever needed
/// (001-FR-018).</summary>
public sealed class ContentRetentionService(IContentRetentionStore store, IContentDeleter content)
{
    public const int BatchSize = 50;
    public const int MaximumBatches = 20;

    public async Task<ContentRetentionResult> RunCycleAsync(CancellationToken ct)
    {
        int deleted = 0, failed = 0;
        for (var batch = 0; batch < MaximumBatches; batch++)
        {
            var claimed = await store.ClaimAsync(BatchSize, ct);
            foreach (var key in claimed)
            {
                try { await content.DeleteAsync(key, ct); }
                // Still claimed: offered again when the claim lapses.
                catch (ContentUnavailableException) { failed++; continue; }
                await store.ConfirmAsync(key, ct);
                deleted++;
            }
            if (claimed.Count < BatchSize) break;
        }
        try { await content.RemoveLeftoversAsync(IContentDeleter.LeftoverAge, ct); }
        catch (ContentUnavailableException) { failed++; }
        return new(deleted, failed);
    }
}
