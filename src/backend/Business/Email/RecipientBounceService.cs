using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

// Only a provenance-verified transport adapter may classify feedback.
// Hard means definitive recipient-specific nonexistence, not a generic SMTP 5xx.
public enum RecipientBounceKind { Temporary = 1, Hard = 2 }
public enum BounceRecordStatus { Denied, Recorded, Unchanged, RecordedWithTenantHold }

public interface IRecipientBounceStore
{
    Task<BounceRecordStatus> RecordAsync(Guid tenantId,Guid messageId,string recipient,RecipientBounceKind kind,CancellationToken ct);
}

public sealed class RecipientBounceService(IRecipientBounceStore store)
{
    public Task<BounceRecordStatus> RecordAsync(Guid tenantId,Guid messageId,string? recipient,RecipientBounceKind kind,CancellationToken ct) =>
        tenantId!=Guid.Empty && messageId!=Guid.Empty && Enum.IsDefined(kind) &&
        SenderAddress.Normalize(recipient) is { } canonical
            ? store.RecordAsync(tenantId,messageId,canonical,kind,ct)
            : Task.FromResult(BounceRecordStatus.Denied);
}
