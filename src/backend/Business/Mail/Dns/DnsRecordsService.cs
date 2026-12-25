using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public sealed record DnsRecordsSettings(MailPlatformHosts Platform, bool DkimEnabled, bool RequireAuthenticatedData);

public enum SpfIncludeSource { Platform, Organization }
public enum DkimRecords { Disabled, None, Present }

public sealed record DnsRecordView(DesiredDnsRecord Record, string RelativeName, bool KeyPublicationVerified,
    DnsRecordCheck? Check);

/// <param name="Transport">The delivery method in use, or null when nothing can be sent yet.</param>
/// <param name="SpfIncludeEditable">The organization enters the include of its own relay.</param>
public sealed record DomainDnsView(DomainRegistration Domain, string Zone, TransportKind? Transport, string? SpfInclude,
    SpfIncludeSource? Source, bool SpfIncludeEditable, DkimRecords Dkim, IReadOnlyList<DnsRecordView> Records,
    DateTimeOffset? CheckedAt);

public sealed record DnsRecordsResult(DomainStatus Status, DomainDnsView? View = null);

/// <summary>The records a domain needs and what the trusted resolver answers for them. Reading and checking
/// never record a proof: the domain and DKIM verifications do.</summary>
public sealed class DnsRecordsService(IDomainDnsStore store, IDkimKeyStore keys, ITransportConfigurationStore transports,
    IDnsLookup lookup, IDomainMailCapabilities capabilities, DomainAdmissionPolicy policy, DnsRecordsSettings settings,
    ISenderReadinessStore readiness, TimeProvider clock)
{
    private const int CheckAttempts = 2;
    private const int MaximumLookups = 10;

    public async Task<DnsRecordsResult> ReadAsync(MembershipActor actor, Guid domainId, CancellationToken ct) =>
        await ComposeAsync(actor, domainId, 0, ct);

    public async Task<DnsRecordsResult> CheckAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        var slots = DomainRegistrationService.QuerySlots;
        if (!await slots.WaitAsync(0, ct)) return new(DomainStatus.Throttled);
        try
        {
            var composed = await ComposeAsync(actor, domainId, CheckAttempts, ct);
            if (composed.View is not { } view) return composed;
            var checks = await ObserveAsync(view, ct);
            // The actor and the domain may have changed while the resolver was answering.
            var (status, current) = await store.ReadAsync(actor, domainId, 0, ct);
            if (current is null) return new(status);
            var domain = Allowed(current.Domain);
            if ((domain.Claimed, domain.Verified, domain.Enabled) != (view.Domain.Claimed, view.Domain.Verified, view.Domain.Enabled))
                return new(DomainStatus.Conflict);
            return new(DomainStatus.Success, view with
            {
                Records = view.Records.Select((x, i) => x with { Check = checks[i] }).ToArray(),
                CheckedAt = clock.GetUtcNow()
            });
        }
        finally { slots.Release(); }
    }

    public async Task<DnsRecordsResult> SaveSpfIncludeAsync(MembershipActor actor, Guid domainId, string? include,
        CancellationToken ct)
    {
        var (status, state) = await store.ReadAsync(actor, domainId, 0, ct);
        if (state is null) return new(status);
        var transport = await transports.ReadAsync(actor, ct);
        if (transport is null) return new(DomainStatus.Forbidden);
        if (transport is not { Status: TransportSelectionStatus.Selected, Selected: TransportKind.TenantRelay, Relay: { } relay })
            return new(DomainStatus.Conflict);
        string? host = null;
        if (!string.IsNullOrWhiteSpace(include))
        {
            host = SpfRecord.IncludeHost(include);
            if (host is null) return new(DomainStatus.Invalid);
        }
        status = await store.SaveSpfIncludeAsync(actor, domainId, relay.Host, host, ct);
        return status == DomainStatus.Success ? await ReadAsync(actor, domainId, ct) : new(status);
    }

    private async Task<DnsRecordsResult> ComposeAsync(MembershipActor actor, Guid domainId, int attempts, CancellationToken ct)
    {
        var (status, state) = await store.ReadAsync(actor, domainId, attempts, ct);
        if (state is null) return new(status);
        var domain = Allowed(state.Domain);
        var transport = await transports.ReadAsync(actor, ct);
        if (transport is null) return new(DomainStatus.Forbidden);
        var kind = transport.Status == TransportSelectionStatus.Selected ? transport.Selected : null;
        var tenantRelay = kind == TransportKind.TenantRelay;
        var entered = tenantRelay && string.Equals(state.RelayHost, transport.Relay?.Host, StringComparison.OrdinalIgnoreCase)
            ? state.SpfInclude : null;
        var include = SenderDnsRequirements.RelayInclude(kind, settings.Platform.SpfInclude, entered);
        DirectDns? direct = null;
        if (kind == TransportKind.Direct)
        {
            direct = await readiness.ReadDirectDnsAsync(actor, ct);
            if (direct is null) return new(DomainStatus.Forbidden);
            include = direct.SpfInclude;
        }

        IReadOnlyList<PendingDkimKey> current = [];
        if (settings.DkimEnabled)
        {
            var listed = await keys.ListAsync(actor, domainId, ct);
            if (listed.Keys is null) return new(listed.Status);
            current = listed.Keys.Where(x => x.Status != "revoked").ToArray();
        }
        RelayReturnPath? returnPath = null;
        if (kind is TransportKind.PlatformRelay or TransportKind.TenantRelay)
        {
            returnPath = await transports.ReadReturnPathAsync(actor, ct);
            if (returnPath is null) return new(DomainStatus.Forbidden);
        }
        var records = DesiredDnsRecords.Compose(domain,
            current.Select(x => new DkimDnsKey(x.Id, x.TxtName, x.TxtValue, x.Status)).ToArray(),
            direct is not null ? SenderDnsRequirements.ForDirect(domain.Name, direct.ReturnPathLabel, direct.BounceHost, direct.SpfInclude)
                : returnPath is { Aligned: true } ? SenderDnsRequirements.ForAlignedRelay(domain.Name, returnPath.Label, returnPath.BounceHost, include)
                : SenderDnsRequirements.ForRelay(domain.Name, include),
            await capabilities.ReadAsync(actor.TenantId, domainId, ct));
        var zone = policy.RegistrableDomain(domain.Name);
        var views = records.Select(record => new DnsRecordView(record, DesiredDnsRecords.RelativeName(record.Name, zone),
            record.Key is { } key && domain.PolicyAllowed && current.Any(x => x.Id == key.Id && x.PublicationVerified), null)).ToArray();
        return new(DomainStatus.Success, new(domain, zone, kind, include,
            include is null ? null : tenantRelay ? SpfIncludeSource.Organization : SpfIncludeSource.Platform, tenantRelay,
            !settings.DkimEnabled ? DkimRecords.Disabled : current.Count == 0 ? DkimRecords.None : DkimRecords.Present,
            views, null));
    }

    private DomainRegistration Allowed(DomainRegistration domain) => policy.IsAllowed(domain.Name) ? domain :
        domain with { Verified = false, VerifiedUntil = null, PolicyAllowed = false };

    private async Task<DnsRecordCheck[]> ObserveAsync(DomainDnsView view, CancellationToken ct)
    {
        var records = view.Records.Select(x => x.Record).ToArray();
        var observed = await Task.WhenAll(records.Select(x => ObserveAsync(x.Name, x.Type, ct)));
        var checks = records.Select((x, i) => DnsRecordStatus.Evaluate(x, observed[i])).ToArray();
        // A record that is missing may have been entered with the zone appended again.
        var missing = Enumerable.Range(0, records.Length)
            .Where(i => checks[i].State == DnsRecordState.Missing && records[i].Name.Length + view.Zone.Length < 253)
            .Take(Math.Max(0, MaximumLookups - records.Length)).ToArray();
        var doubled = await Task.WhenAll(missing.Select(i => ObserveAsync(records[i].Name + "." + view.Zone, records[i].Type, ct)));
        for (var i = 0; i < missing.Length; i++)
            checks[missing[i]] = DnsRecordStatus.Evaluate(records[missing[i]], observed[missing[i]], doubled[i]);
        return checks;
    }

    private async Task<DnsObservation> ObserveAsync(string name, DnsRecordType type, CancellationToken ct)
    {
        var result = await lookup.LookupAsync(name, type, ct);
        if (result.Status == DnsLookupStatus.Unavailable || settings.RequireAuthenticatedData && !result.Authenticated)
            return new(false, []);
        return new(true, result.Answers.Select(x => type == DnsRecordType.Mx ? x.Preference + " " + x.Value : x.Value).ToArray(),
            result.CanonicalName == name ? null : result.CanonicalName);
    }
}
