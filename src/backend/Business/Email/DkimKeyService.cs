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
    IReadOnlyList<string> TxtSegments, string PublicKey, DateTimeOffset CreatedAt, string Status = "pending")
{
    public static PendingDkimKey From(DkimPublicKey key, DateTimeOffset createdAt) =>
        new(key.Identity.KeyId, key.Identity.DomainId, key.Identity.Selector, key.Identity.TxtName,
            key.TxtValue, key.TxtSegments, key.PublicKey, createdAt);
}
public sealed record DkimCreateResult(DomainStatus Status, PendingDkimKey? Key = null);
public sealed record DkimListResult(DomainStatus Status, IReadOnlyList<PendingDkimKey>? Keys = null);
public interface IDkimKeyStore
{
    Task<DkimListResult> ListAsync(MembershipActor actor, Guid domainId, CancellationToken ct);
    Task<(DomainStatus Status, DomainVerification? Domain)> BeginAsync(MembershipActor actor, Guid domainId, CancellationToken ct);
    Task<DkimCreateResult> CompleteAsync(MembershipActor actor, DomainVerification domain, DkimCreationMaterial key, CancellationToken ct);
}

public sealed class DkimKeyService(IDkimKeyStore store, IDkimKeyGenerator generator, DomainAdmissionPolicy policy)
{
    private static readonly SemaphoreSlim GenerationSlot = new(1, 1);
    public Task<DkimListResult> ListAsync(MembershipActor actor, Guid domainId, CancellationToken ct) =>
        store.ListAsync(actor, domainId, ct);

    public async Task<DkimCreateResult> CreateAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        if (!await GenerationSlot.WaitAsync(0, ct)) return new(DomainStatus.Throttled);
        try
        {
            var (status, domain) = await store.BeginAsync(actor, domainId, ct);
            if (domain is null) return new(status);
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
