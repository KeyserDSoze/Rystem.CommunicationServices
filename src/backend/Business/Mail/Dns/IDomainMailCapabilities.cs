using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public interface IDomainMailCapabilities
{
    Task<DomainMailCapabilities> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct);
}

/// <summary>Until features 004 and 009 exist, no domain receives mail or has mailboxes.</summary>
public sealed class NoDomainMailCapabilities : IDomainMailCapabilities
{
    public Task<DomainMailCapabilities> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct) =>
        Task.FromResult(DomainMailCapabilities.None);
}
