using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public sealed record TransportSelection(Guid TenantId, TransportKind Kind, long ConfigurationRevision, long PolicyRevision,
    Guid? IpPoolId, TimeSpan RetryWindow, ReturnPathMode ReturnPathMode);
public sealed record TransportSelectionResult(TransportSelectionStatus Status, TransportSelection? Selection = null);

public interface ITransportSelector
{
    /// <summary>What the organization has selected now.</summary>
    Task<TransportSelectionResult> SelectAsync(Guid tenantId, CancellationToken ct);
    /// <summary>Revalidates the kind recorded on a message; never answers with another one.</summary>
    Task<TransportSelectionResult> ResolveAsync(Guid tenantId, TransportKind kind, CancellationToken ct);
}
