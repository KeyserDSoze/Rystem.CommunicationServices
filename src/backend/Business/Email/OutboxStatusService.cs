using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

// AcceptedByTransport is SMTP acceptance, never proof of final mailbox delivery.
public enum OutboxMessageState { Pending, Leased, HandingOff, AcceptedByTransport, Failed, Uncertain }
public enum OutboxMessageFailure { RetryExhausted, HandoffUnknown, AuthorizationDenied, PermanentFailure, RecipientSuppressed, Expired,
    AttachmentRejected, MessageTooLarge }
public sealed record OutboxMessageStatus(Guid MessageId,OutboxMessageState State,int AttemptCount,
    DateTimeOffset CreatedAt,DateTimeOffset? CompletedAt,OutboxMessageFailure? Failure,int TemporaryBounces=0,int HardBounces=0)
{
    public TransportKind? Transport { get; init; }
    public IReadOnlyList<OutboxRecipientStatus> Recipients { get; init; } = [];
}

/// <param name="Index">Position in the envelope recipient list: To, then Cc, then Bcc. Never the address.</param>
/// <param name="State">pending, relayed, delivered, deferred, bounced, failed or uncertain.</param>
public sealed record OutboxRecipientStatus(int Index,string State,int AttemptCount,int? SmtpCode,string? EnhancedStatus,
    string? Reason,DateTimeOffset UpdatedAt);

public interface IOutboxStatusStore
{
    Task<OutboxMessageStatus?> ReadAsync(Guid tenantId,Guid keyId,Guid messageId,CancellationToken ct);
    /// <summary>Events after a sequence, oldest first; null when the key has no such message.</summary>
    Task<IReadOnlyList<MailEvent>?> ReadEventsAsync(Guid tenantId,Guid keyId,Guid messageId,int after,int limit,
        CancellationToken ct);
}

// Identity must come from trusted credential authentication, not an external DTO.
// A missing result deliberately does not distinguish absent, foreign or inaccessible messages.
public sealed class OutboxStatusService(IOutboxStatusStore store)
{
    public Task<OutboxMessageStatus?> ReadAsync(AuthenticatedApiKey identity,Guid messageId,CancellationToken ct) =>
        identity is not null && identity.TenantId!=Guid.Empty && identity.KeyId!=Guid.Empty && messageId!=Guid.Empty
            ? store.ReadAsync(identity.TenantId,identity.KeyId,messageId,ct)
            : Task.FromResult<OutboxMessageStatus?>(null);

    public const int MaximumEvents=100;

    public async Task<MailEventPage?> ReadEventsAsync(AuthenticatedApiKey identity,Guid messageId,int after,int limit,
        CancellationToken ct)
    {
        if(after<0 || limit is <1 or > MaximumEvents) throw new ArgumentOutOfRangeException(nameof(limit));
        if(identity is null || identity.TenantId==Guid.Empty || identity.KeyId==Guid.Empty || messageId==Guid.Empty) return null;
        // One more than asked says whether another page exists.
        if(await store.ReadEventsAsync(identity.TenantId,identity.KeyId,messageId,after,limit+1,ct) is not { } found)
            return null;
        return found.Count<=limit ? new(found,null) : new(found.Take(limit).ToArray(),found[limit-1].Sequence);
    }
}
