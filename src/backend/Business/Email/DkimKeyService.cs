using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public sealed class DkimCreationMaterial(DkimPublicKey publicKey, string wrappingKeyId, byte[] envelope)
{
    public DkimPublicKey PublicKey { get; } = publicKey;
    [JsonIgnore] public string WrappingKeyId { get; } = wrappingKeyId;
    [JsonIgnore] public byte[] Envelope { get; } = envelope;
}
public interface IDkimKeyGenerator { DkimCreationMaterial Generate(DkimKeyIdentity identity); }
public sealed record PendingDkimKey(Guid Id, Guid DomainId, string Selector, string TxtName, string TxtValue,
    IReadOnlyList<string> TxtSegments, string PublicKey, DateTimeOffset CreatedAt, string Status = "pending", bool PublicationVerified = false, DateTimeOffset? PublicationVerifiedUntil = null)
{
    public static PendingDkimKey From(DkimPublicKey key, DateTimeOffset createdAt) =>
        new(key.Identity.KeyId, key.Identity.DomainId, key.Identity.Selector, key.Identity.TxtName,
            key.TxtValue, key.TxtSegments, key.PublicKey, createdAt);
}
public sealed record DkimCreateResult(DomainStatus Status, PendingDkimKey? Key = null, DomainReason Reason = DomainReason.None);
public sealed record DkimListResult(DomainStatus Status, IReadOnlyList<PendingDkimKey>? Keys = null, string? DomainName = null);
public enum DkimPublicationOutcome { Verified, Missing, Unavailable }
public sealed record DkimPublicationAttempt(DomainVerification Domain, DkimPublicKey Key, long Version);
public interface IDkimKeyStore
{
    Task<(DomainStatus Status, DkimPublicationAttempt? Attempt)> BeginPublicationAsync(MembershipActor actor, Guid domainId, Guid keyId, CancellationToken ct);
    Task<DkimCreateResult> CompletePublicationAsync(MembershipActor actor, DkimPublicationAttempt attempt, DkimPublicationOutcome outcome, CancellationToken ct);
    Task<DomainStatus> ActivateAsync(MembershipActor actor, Guid domainId, Guid keyId, Guid? expectedActiveKeyId, CancellationToken ct);
    Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid domainId, Guid keyId, CancellationToken ct);
    Task<DkimListResult> ListAsync(MembershipActor actor, Guid domainId, CancellationToken ct);
    Task<(DomainStatus Status, DomainVerification? Domain, DomainReason Reason)> BeginAsync(MembershipActor actor, Guid domainId, CancellationToken ct);
    Task<DkimCreateResult> CompleteAsync(MembershipActor actor, DomainVerification domain, DkimCreationMaterial key, CancellationToken ct);
}

public sealed class DkimKeyService(IDkimKeyStore store, IDkimKeyGenerator generator, DomainAdmissionPolicy policy, IDomainDns dns)
{
    private static readonly SemaphoreSlim GenerationSlot = new(1, 1);
    public Task<DomainStatus> ActivateAsync(MembershipActor actor, Guid domainId, Guid keyId, Guid? expectedActiveKeyId, CancellationToken ct) =>
        store.ActivateAsync(actor, domainId, keyId, expectedActiveKeyId, ct);

    public Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid domainId, Guid keyId, CancellationToken ct) =>
        store.RevokeAsync(actor, domainId, keyId, ct);

    public async Task<DkimListResult> ListAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        var result = await store.ListAsync(actor, domainId, ct);
        if (result.Keys is null || policy.IsAllowed(result.DomainName)) return result;
        return result with { Keys = result.Keys.Select(key =>
            key with { PublicationVerified = false, PublicationVerifiedUntil = null }).ToArray() };
    }

    public async Task<DkimCreateResult> VerifyPublicationAsync(MembershipActor actor, Guid domainId, Guid keyId, CancellationToken ct)
    {
        var slots = DomainRegistrationService.QuerySlots;
        if (!await slots.WaitAsync(0, ct)) return new(DomainStatus.Throttled);
        try
        {
            var (status, attempt) = await store.BeginPublicationAsync(actor, domainId, keyId, ct);
            if (attempt is null) return new(status);
            if (!policy.IsAllowed(attempt.Key.Identity.DomainName)) return new(DomainStatus.Conflict);
            var records = await dns.ReadTxtAsync(attempt.Key.Identity.TxtName, ct);
            var outcome = records is null ? DkimPublicationOutcome.Unavailable :
                attempt.Key.MatchesPublication(records)
                    ? DkimPublicationOutcome.Verified : DkimPublicationOutcome.Missing;
            return await store.CompletePublicationAsync(actor, attempt, outcome, ct);
        }
        finally { slots.Release(); }
    }

    public async Task<DkimCreateResult> CreateAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        if (!await GenerationSlot.WaitAsync(0, ct)) return new(DomainStatus.Throttled);
        try
        {
            var (status, domain, reason) = await store.BeginAsync(actor, domainId, ct);
            if (domain is null) return new(status, Reason: reason);
            var identity = new DkimKeyIdentity(actor.TenantId, domainId, Guid.NewGuid(), domain.Domain.Name);
            if (!identity.IsValid() || !policy.IsAllowed(identity.DomainName)) return new(DomainStatus.Conflict);
            ct.ThrowIfCancellationRequested();
            var material = generator.Generate(identity);
            ct.ThrowIfCancellationRequested();
            return await store.CompleteAsync(actor, domain, material, ct);
        }
        finally { GenerationSlot.Release(); }
    }
}
