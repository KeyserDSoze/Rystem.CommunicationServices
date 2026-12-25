using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public sealed record StoredRelay(string Host, int Port, RelayTlsMode Tls, string Username)
{
    public override string ToString() => "StoredRelay [redacted]";
}

/// <summary>A tenant's saved choice and the platform policy it is checked against.</summary>
public sealed record StoredTransport(TransportKind? Selected, StoredRelay? Relay, ReturnPathMode ReturnPathMode,
    int RetryWindowHours, long Revision, TransportPolicy Policy, long PolicyRevision)
{
    public TransportSelectionStatus Status => TransportRules.Evaluate(Selected, Policy, Relay is not null);
}

public sealed record StoredRelaySecret(StoredRelay Relay, ProtectedCredential Credential, long CredentialRevision)
{
    public override string ToString() => "StoredRelaySecret [redacted]";
}

/// <summary>A null relay keeps the saved one; a null credential keeps the saved password.</summary>
public sealed record TransportSave(TransportKind Selected, StoredRelay? Relay, ProtectedCredential? Credential,
    ReturnPathMode ReturnPathMode, int RetryWindowHours, long ExpectedRevision);

public sealed record OrganizationTransportPolicy(TransportPolicy Policy, long Revision, TransportKind? Selected);
/// <param name="Aligned">The selected relay sends from the return-path host of the sender's domain.</param>
public sealed record RelayReturnPath(bool Aligned, string Label, string? BounceHost);
public sealed record PlatformRelaySettings(StoredRelay? Relay, ReturnPathMode ReturnPathMode, long Revision);

public enum TransportOutcome
{
    Success, Forbidden, NotFound, VersionConflict, NotAllowed, RelayRequired, PasswordRequired, HostInvalid,
    AddressNotAllowed, PortNotAllowed, ReturnPathUnavailable, FeatureDisabled, DirectUnavailable, Invalid, Throttled
}

public interface ITransportConfigurationStore
{
    /// <returns>Null when the actor is not a current administrator of the organization.</returns>
    Task<StoredTransport?> ReadAsync(MembershipActor actor, CancellationToken ct);
    Task<TransportOutcome> SaveAsync(MembershipActor actor, TransportSave save, CancellationToken ct);
    /// <returns>Null when the actor is not a current administrator of the organization.</returns>
    Task<RelayReturnPath?> ReadReturnPathAsync(MembershipActor actor, CancellationToken ct);
    Task<TransportOutcome> ReserveTestAsync(MembershipActor actor, CancellationToken ct);
    Task<StoredRelaySecret?> ReadSecretAsync(MembershipActor actor, CancellationToken ct);
}

/// <summary>Platform administration; every operation checks the actor again in the database.</summary>
public interface IPlatformDeliveryStore
{
    Task<(TransportOutcome Outcome, OrganizationTransportPolicy? Policy)> ReadPolicyAsync(MembershipActor actor,
        Guid organization, CancellationToken ct);
    Task<TransportOutcome> SavePolicyAsync(MembershipActor actor, Guid organization, TransportPolicy policy,
        long expectedRevision, CancellationToken ct);
    Task<PlatformRelaySettings?> ReadRelayAsync(MembershipActor actor, CancellationToken ct);
    Task<TransportOutcome> SaveRelayAsync(MembershipActor actor, StoredRelay relay, ProtectedCredential? credential,
        ReturnPathMode returnPathMode, long expectedRevision, CancellationToken ct);
    Task<TransportOutcome> ReserveRelayTestAsync(MembershipActor actor, CancellationToken ct);
    Task<StoredRelaySecret?> ReadRelaySecretAsync(MembershipActor actor, CancellationToken ct);
}

public enum RelayTestResult
{
    Ok, NotConfigured, DnsFailed, AddressNotAllowed, ConnectFailed, TlsFailed, AuthenticationFailed, Timeout, Failed
}

/// <summary>Connects, secures and authenticates to a relay without offering it a message.</summary>
public interface IRelayProbe
{
    Task<RelayTestResult> TestAsync(StoredRelay relay, string password, bool allowPrivate, CancellationToken ct);
}

/// <summary>What the deployment permits beyond public relay destinations.</summary>
public sealed record RelayDestinationRules(bool AllowPrivateTenantRelay = false, bool AllowPrivatePlatformRelay = false);
