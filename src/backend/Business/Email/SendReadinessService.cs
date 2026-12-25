using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

/// <summary>What this host knows from its configuration. A worker counts as disabled only when this host
/// would run it and was told not to; elsewhere only the data shows whether it runs.</summary>
public sealed record SendReadinessSettings(bool DkimEnabled, bool RefreshDisabled, bool RetentionDisabled, string? PublicApiBaseUrl);

public enum ReadinessState { Ok, Attention, Blocked }
public sealed record ReadinessCheck(string Code, ReadinessState State, string? Reason = null, DateTimeOffset? Until = null);
public sealed record SendReadiness(ReadinessState State, string? PublicApiBaseUrl, ReadinessSender? Example,
    IReadOnlyList<ReadinessCheck> Checks);

/// <summary>Reports configuration and recent evidence. It promises nothing about delivery.</summary>
public sealed class SendReadinessService(ISendReadinessStore store, SendReadinessSettings settings, ITransportSelector transports,
    ISenderReadinessStore domains)
{
    private const int Capacity = 10_000;
    // A proof lasts 24 hours and is renewed at 12: less than 11 left means nothing is renewing it.
    private static readonly TimeSpan Lapsing = TimeSpan.FromHours(11);

    public async Task<SendReadiness?> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        if (await store.ReadAsync(actor, ct) is not { } facts) return null;
        var signing = settings.DkimEnabled && facts.DkimReady;
        var sender = signing && facts.ReadySender is not null;
        var granted = sender && facts.GrantedSender is not null;
        // The store has checked the actor; the selection is the one that enqueue applies.
        var selected = await transports.SelectAsync(actor.TenantId, ct);
        var transport = selected.Status;
        // Direct delivery refuses every domain that lacks its records, so one ready domain is part of the method.
        var unready = selected.Selection?.Kind == TransportKind.Direct &&
            (await domains.ListAsync(actor, ct))?.Any(x => x.Ready) != true;
        ReadinessCheck[] checks =
        [
            facts.DomainVerified ? Ok("domain_verified")
                : Blocked("domain_verified", facts.DomainRegistered ? "not_verified" : "no_domain"),
            Proof(facts),
            Dkim(facts),
            sender ? Ok("sender_enabled") : Blocked("sender_enabled", signing ? "no_sender" : "waiting"),
            granted ? Ok("api_key") : Blocked("api_key", sender ? "no_key" : "waiting"),
            unready ? Blocked("transport", "sender_domain_not_ready")
                : transport == TransportSelectionStatus.Selected ? Ok("transport")
                : Blocked("transport", transport == TransportSelectionStatus.NotAllowed ? "transport_not_allowed" : "no_transport"),
            facts.Unfinished >= Capacity ? Blocked("queue", "full")
                : facts.BounceHold ? Blocked("queue", "bounce_hold")
                : facts.OldestUnfinished < facts.CheckedAt - TimeSpan.FromMinutes(5) ? Attention("queue", "delayed")
                : Ok("queue"),
            settings.RetentionDisabled ? Attention("retention", "disabled")
                : facts.PayloadOverdue ? Attention("retention", "overdue") : Ok("retention"),
            settings.PublicApiBaseUrl is null ? Attention("public_api", "no_url") : Ok("public_api"),
            facts.RecentlySent ? Ok("test_message") : Attention("test_message", "none_recent")
        ];
        return new(checks.Max(x => x.State), settings.PublicApiBaseUrl,
            granted ? facts.GrantedSender : sender ? facts.ReadySender : null, checks);
    }

    private ReadinessCheck Proof(SendReadinessFacts facts)
    {
        if (!facts.DomainVerified) return Blocked("dns_proof", facts.ProofLapsed ? "expired" : "waiting");
        var earliest = facts.DkimUntil < facts.ProofUntil ? facts.DkimUntil : facts.ProofUntil;
        if (settings.RefreshDisabled) return Attention("dns_proof", "refresh_disabled", earliest);
        if (facts.ProofUntil < facts.CheckedAt + Lapsing) return Attention("dns_proof", "expiring", facts.ProofUntil);
        return facts.ProofLapsed ? Attention("dns_proof", "expired") : Ok("dns_proof");
    }

    private ReadinessCheck Dkim(SendReadinessFacts facts) =>
        !settings.DkimEnabled ? Blocked("dkim_active", "disabled")
        : !facts.DomainVerified ? Blocked("dkim_active", "waiting")
        : !facts.DkimReady ? Blocked("dkim_active", "no_key")
        : facts.DkimUntil < facts.CheckedAt + Lapsing ? Attention("dkim_active", "expiring", facts.DkimUntil)
        : Ok("dkim_active");

    private static ReadinessCheck Ok(string code) => new(code, ReadinessState.Ok);
    private static ReadinessCheck Attention(string code, string reason, DateTimeOffset? until = null) =>
        new(code, ReadinessState.Attention, reason, until);
    private static ReadinessCheck Blocked(string code, string reason) => new(code, ReadinessState.Blocked, reason);
}
