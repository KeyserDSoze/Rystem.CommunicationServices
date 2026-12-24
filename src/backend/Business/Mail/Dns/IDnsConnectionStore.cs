using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public enum DnsCredentialKind { ManagedIdentity = 1, ServicePrincipal = 2, ApiToken = 3, AccessKey = 4, ServiceAccount = 5 }
public enum DnsConnectionStatus { Active, CheckFailed, Revoked }

/// <summary>One organization's authorization of one zone. It never holds the secret.</summary>
/// <param name="Types">The record types the administrator consented to be written.</param>
public sealed record DnsConnection(Guid TenantId, Guid Id, DnsProviderKind Provider, DnsCredentialKind Credential,
    string ZoneResource, string ZoneName, IReadOnlyList<DnsRecordType> Types, Guid? DirectoryId, Guid? ApplicationId,
    DnsConnectionStatus Status, DnsProviderStatus? LastCheck, DateTimeOffset? CheckedAt, DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt);

public sealed record DnsStoredConnection(DnsConnection Connection, ProtectedCredential? Secret);

public interface IDnsConnectionStore
{
    /// <summary>The names of the organization's domains, after confirming the actor and counting provider calls
    /// against its budget.</summary>
    Task<(DomainStatus Status, IReadOnlyList<string>? Domains)> BeginAsync(MembershipActor actor, int calls, CancellationToken ct);
    Task<(DomainStatus Status, IReadOnlyList<DnsConnection>? Connections)> ListAsync(MembershipActor actor, CancellationToken ct);
    Task<(DomainStatus Status, DnsStoredConnection? Stored)> ReadAsync(MembershipActor actor, Guid id, CancellationToken ct);
    /// <summary>Saves the connection with the consent that allows it. A conflict means the zone is already connected.</summary>
    Task<DomainStatus> CreateAsync(MembershipActor actor, DnsStoredConnection connection, string consentVersion, CancellationToken ct);
    /// <param name="replacement">A new secret, saved with the outcome of its check.</param>
    Task<DomainStatus> SaveCheckAsync(MembershipActor actor, Guid id, DnsConnectionStatus status, DnsProviderStatus check,
        ProtectedCredential? replacement, CancellationToken ct);
    /// <summary>Erases the secret and stops pending operations. Published records stay.</summary>
    Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid id, CancellationToken ct);
}
