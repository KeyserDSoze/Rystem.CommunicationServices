namespace Rystem.CommunicationServices.Business.Email;

// AcceptedByTransport is SMTP acceptance, never proof of final mailbox delivery.
public enum OutboxMessageState { Pending, Leased, HandingOff, AcceptedByTransport, Failed, Uncertain }
public enum OutboxMessageFailure { RetryExhausted, HandoffUnknown, AuthorizationDenied, PermanentFailure, RecipientSuppressed, Expired }
public sealed record OutboxMessageStatus(Guid MessageId,OutboxMessageState State,int AttemptCount,
    DateTimeOffset CreatedAt,DateTimeOffset? CompletedAt,OutboxMessageFailure? Failure,int TemporaryBounces=0,int HardBounces=0);

public interface IOutboxStatusStore
{
    Task<OutboxMessageStatus?> ReadAsync(Guid tenantId,Guid keyId,Guid messageId,CancellationToken ct);
}

// Identity must come from trusted credential authentication, not an external DTO.
// A missing result deliberately does not distinguish absent, foreign or inaccessible messages.
public sealed class OutboxStatusService(IOutboxStatusStore store)
{
    public Task<OutboxMessageStatus?> ReadAsync(AuthenticatedApiKey identity,Guid messageId,CancellationToken ct) =>
        identity is not null && identity.TenantId!=Guid.Empty && identity.KeyId!=Guid.Empty && messageId!=Guid.Empty
            ? store.ReadAsync(identity.TenantId,identity.KeyId,messageId,ct)
            : Task.FromResult<OutboxMessageStatus?>(null);
}
