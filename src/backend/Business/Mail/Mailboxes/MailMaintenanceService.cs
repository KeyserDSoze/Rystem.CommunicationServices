namespace Rystem.CommunicationServices.Business.Mail.Mailboxes;

public sealed record PurgeableContent(ContentKey Key, Guid Lease);

/// <summary>Only the bounded functions of the maintenance role.</summary>
public interface IMailMaintenanceStore
{
    /// <returns>Entries and mailboxes removed.</returns>
    Task<int> ExpireAsync(int limit, CancellationToken ct);
    Task<IReadOnlyList<PurgeableContent>> ClaimContentAsync(int limit, CancellationToken ct);
    Task<bool> ForgetContentAsync(PurgeableContent content, CancellationToken ct);
}

/// <summary>One pass of retention and content removal, in bounded batches (008-FR-018, US-05).</summary>
public sealed class MailMaintenanceService(IMailMaintenanceStore store, IContentStore content)
{
    private const int EntryBatch = 500, ContentBatch = 100, Rounds = 20;

    /// <returns>Entries removed and objects deleted.</returns>
    public async Task<(int Entries, int Objects)> RunAsync(CancellationToken ct)
    {
        var entries = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var removed = await store.ExpireAsync(EntryBatch, ct);
            entries += removed;
            if (removed == 0) break;
        }
        var objects = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var claimed = await store.ClaimContentAsync(ContentBatch, ct);
            foreach (var item in claimed)
            {
                // The object first: a record left behind is claimed again after its lease, an object never would be.
                try { await content.DeleteAsync(item.Key, ct); }
                catch (ContentUnavailableException) { continue; }
                if (await store.ForgetContentAsync(item, ct)) objects++;
            }
            if (claimed.Count < ContentBatch) break;
        }
        // Tried again at the next pass.
        try { await content.RemoveLeftoversAsync(IContentDeleter.LeftoverAge, ct); }
        catch (ContentUnavailableException) { }
        return (entries, objects);
    }
}
