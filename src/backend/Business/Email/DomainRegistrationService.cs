using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public enum DomainStatus { Success, Invalid, Forbidden, NotFound, Conflict, ProofMissing, DnsUnavailable, Throttled, InUse }
/// <summary>Why a request was refused, where the status alone does not tell.</summary>
public enum DomainReason { None, LimitReached, AlreadyExists, NotVerified, VersionConflict, AddressInvalid, ServiceArchived }
public sealed record DomainResult(DomainStatus Status, DomainRegistration? Domain = null, DomainReason Reason = DomainReason.None);
public sealed record DomainVerification(DomainRegistration Domain, long Version);
public sealed record DomainDiagnostics(Guid DomainId, string Scope, SpfPublication Spf, DmarcPublication Dmarc);
public sealed record DomainDiagnosticsResult(DomainStatus Status, DomainDiagnostics? Diagnostics = null);

public interface IDomainRegistrationStore
{
    Task<IReadOnlyList<DomainRegistration>> ListAsync(Guid tenantId, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null);
    Task<DomainResult> RegisterAsync(MembershipActor actor, Guid id, string name, string token, CancellationToken ct,
        Guid? serviceId = null);
    Task<(DomainStatus Status, DomainVerification? Attempt)> BeginVerificationAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<(DomainStatus Status, DomainVerification? Attempt)> BeginDiagnosticsAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<DomainStatus> CheckDiagnosticsAsync(MembershipActor actor, DomainVerification attempt, CancellationToken ct);
    Task<DomainStatus> SetEnabledAsync(MembershipActor actor, Guid id, bool enabled, CancellationToken ct);
    Task<DomainStatus> ReleaseAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<DomainResult> CompleteVerificationAsync(MembershipActor actor, DomainVerification attempt, bool matched, CancellationToken ct);
}

public sealed class DomainRegistrationService(IDomainRegistrationStore store, IDomainDns dns, DomainAdmissionPolicy policy)
{
    internal static readonly SemaphoreSlim QuerySlots = new(8, 8);
    public async Task<IReadOnlyList<DomainRegistration>> ListAsync(Guid tenantId, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null)
    {
        var domains = await store.ListAsync(tenantId, after, limit, ct, serviceId);
        return domains.Select(domain => policy.IsAllowed(domain.Name) ? domain :
            domain with { Verified = false, VerifiedUntil = null, PolicyAllowed = false }).ToArray();
    }

    public Task<DomainResult> RegisterAsync(MembershipActor actor, string? name, CancellationToken ct, Guid? serviceId = null)
    {
        var normalized = DomainName.Normalize(name);
        return normalized is null || !policy.IsAllowed(normalized) ? Task.FromResult(new DomainResult(DomainStatus.Invalid)) :
            store.RegisterAsync(actor, Guid.NewGuid(), normalized,
                "rystem-verification=" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(), ct, serviceId);
    }

    public Task<DomainStatus> SetEnabledAsync(MembershipActor actor, Guid id, bool enabled, CancellationToken ct) =>
        store.SetEnabledAsync(actor, id, enabled, ct);

    public Task<DomainStatus> ReleaseAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        store.ReleaseAsync(actor, id, ct);

    public async Task<DomainDiagnosticsResult> DiagnoseAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        if (!await QuerySlots.WaitAsync(0, ct)) return new(DomainStatus.Throttled);
        try
        {
            var (status, attempt) = await store.BeginDiagnosticsAsync(actor, id, ct);
            if (attempt is null) return new(status);
            if (!policy.IsAllowed(attempt.Domain.Name)) return new(DomainStatus.Conflict);
            var spf = PublicationDiagnostics.Spf(await dns.ReadTxtAsync(attempt.Domain.Name, ct));
            var dmarc = PublicationDiagnostics.Dmarc(await dns.ReadTxtAsync("_dmarc." + attempt.Domain.Name, ct));
            status = await store.CheckDiagnosticsAsync(actor, attempt, ct);
            return status == DomainStatus.Success
                ? new(status, new(id, "exact-owner-publication-only", spf, dmarc)) : new(status);
        }
        finally { QuerySlots.Release(); }
    }

    public async Task<DomainResult> VerifyAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        if (!await QuerySlots.WaitAsync(0, ct)) return new(DomainStatus.Throttled);
        try
        {
            var (status, attempt) = await store.BeginVerificationAsync(actor, id, ct);
            if (attempt is null) return new(status);
            if (!policy.IsAllowed(attempt.Domain.Name))
                return await store.CompleteVerificationAsync(actor, attempt, false, ct);
            var records = await dns.ReadTxtAsync(attempt.Domain.TxtName, ct);
            if (records is null) return new(DomainStatus.DnsUnavailable);
            var matched = records.Contains(attempt.Domain.TxtValue, StringComparer.Ordinal);
            return await store.CompleteVerificationAsync(actor, attempt, matched, ct);
        }
        finally { QuerySlots.Release(); }
    }
}
