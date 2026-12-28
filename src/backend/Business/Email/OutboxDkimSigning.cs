using System.Text.Json.Serialization;

namespace Rystem.CommunicationServices.Business.Email;

// Nonsecret exact signing revision; not a public permit and never sufficient by itself.
public sealed record DkimHandoffRevision(Guid TenantId,Guid DomainId,Guid KeyId,long DomainVersion,long PublicationVersion)
{
    public bool Matches(ApiKeySendFence fence) => TenantId!=Guid.Empty && TenantId==fence.TenantId &&
        DomainId!=Guid.Empty && DomainId==fence.DomainId && KeyId!=Guid.Empty &&
        DomainVersion>=0 && DomainVersion==fence.DomainVersion && PublicationVersion>=0;
}

public sealed record SignedOutboundEmail([property:JsonIgnore] OutboundEmail Email,DkimHandoffRevision Revision)
{
    public override string ToString() => "SignedOutboundEmail [redacted]";
}

/// <summary>The turn of a signer that signs one message at a time; disposing it gives the turn to the next.</summary>
public interface ISigningTurn : IDisposable
{
    Task<SignedOutboundEmail?> SignAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct);
}

public interface IOutboxDkimSigner
{
    Task<SignedOutboundEmail?> SignAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct);

    /// <summary>Waits for the turn to sign. A signer without a queue gives one at once.</summary>
    Task<ISigningTurn> TurnAsync(CancellationToken ct) => Task.FromResult<ISigningTurn>(new OwnTurn(this));

    private sealed class OwnTurn(IOutboxDkimSigner signer) : ISigningTurn
    {
        public Task<SignedOutboundEmail?> SignAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct) =>
            signer.SignAsync(lease,unsignedEmail,ct);
        public void Dispose() { }
    }
}
