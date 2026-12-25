using System.Net;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Whether the message travelled encrypted, and whether the certificate proved the host (002-FR-022).</summary>
public enum TlsLevel { None, Unverified, Verified }

/// <summary>A delivery host: its name and the local addresses it may bind.</summary>
public sealed record DeliveryNode(string Name, IReadOnlyList<IPAddress> LocalAddresses);

/// <summary>The sending identity reserved for one direct attempt, within every limit.</summary>
/// <param name="AcceptedAt">When the message was accepted: its Date header at every attempt.</param>
public sealed record DirectRoute(Guid AddressId, IPAddress LocalAddress, IPAddress PublicAddress, string EhloName,
    string ReturnPathLabel, DateTimeOffset AcceptedAt)
{
    public override string ToString() => "DirectRoute [redacted]";
}

/// <param name="Route">Null when the unit was given back to wait, without counting the attempt.</param>
public sealed record DirectReservation(DirectRoute? Route);

public interface IDirectRouteStore
{
    /// <returns>Null when the lease no longer holds.</returns>
    Task<DirectReservation?> ReserveAsync(DeliveryReference reference, DeliveryNode node, CancellationToken ct);
    /// <summary>Frees the reserved session and records how the attempt went.</summary>
    Task<bool> FinishAsync(DeliveryReference reference, TlsLevel? tls, bool throttled, CancellationToken ct);
}

/// <summary>An address whose checks are due, with the platform settings the checks use.</summary>
public sealed record PreflightAssignment(Guid AddressId, long AddressRevision, long ChecksRevision, IPAddress PublicAddress,
    IPAddress LocalAddress, string EhloName, bool StaticConfirmed, string? BounceHost, string? SpfInclude,
    string ReturnPathLabel, IReadOnlyList<string> ProbeDomains, IReadOnlyList<string> Blocklists,
    SigningSample? Signing)
{
    public override string ToString() => "PreflightAssignment [redacted]";
}

/// <summary>A domain with an active DKIM key, with which the host proves that it can open keys.</summary>
public sealed record SigningSample(Guid TenantId, Guid DomainId, string DomainName)
{
    public override string ToString() => "SigningSample [redacted]";
}

public interface IPreflightStore
{
    Task HeartbeatAsync(DeliveryNode node, IReadOnlyCollection<TransportKind> kinds, CancellationToken ct);
    Task<IReadOnlyList<PreflightAssignment>> ClaimPreflightAsync(DeliveryNode node, CancellationToken ct);
    /// <returns>False when the address or the settings changed while the checks ran.</returns>
    Task<bool> CompletePreflightAsync(DeliveryNode node, PreflightAssignment assignment,
        IReadOnlyList<PreflightResult> results, CancellationToken ct);
}
