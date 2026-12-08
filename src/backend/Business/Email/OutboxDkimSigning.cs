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

public interface IOutboxDkimSigner
{
    Task<SignedOutboundEmail?> SignAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct);
}
