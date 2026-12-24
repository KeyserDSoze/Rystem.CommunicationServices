using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <param name="RelayHost">The organization's relay the include was entered for.</param>
public sealed record DomainDnsState(DomainRegistration Domain, string? RelayHost, string? SpfInclude);

public interface IDomainDnsStore
{
    /// <summary>Reads a current domain as the actor, first taking that many manual DNS attempts.</summary>
    Task<(DomainStatus Status, DomainDnsState? State)> ReadAsync(MembershipActor actor, Guid domainId, int attempts,
        CancellationToken ct);
    Task<DomainStatus> SaveSpfIncludeAsync(MembershipActor actor, Guid domainId, string relayHost, string? include,
        CancellationToken ct);
}
