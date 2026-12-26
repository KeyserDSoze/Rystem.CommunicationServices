using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>A zone limited to one organization's domains and the record types it consented to (005-FR-020).
/// Whatever is outside is refused before the provider is called.</summary>
public sealed class BoundedDnsZoneProvider : IDnsZoneProvider
{
    private readonly IDnsZoneProvider inner;
    private readonly string[] domains;
    private readonly HashSet<DnsRecordType> writable;

    public BoundedDnsZoneProvider(IDnsZoneProvider inner, IReadOnlyCollection<string> domains,
        IReadOnlyCollection<DnsRecordType> writable)
    {
        this.inner = inner;
        this.domains = domains.Where(x => AtOrBelow(x, inner.ZoneName)).ToArray();
        this.writable = [.. writable];
    }

    public string ZoneName => inner.ZoneName;
    public void Dispose() => inner.Dispose();
    public Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct) => inner.CheckAccessAsync(ct);

    public Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct) =>
        keys.All(Readable) ? inner.ReadAsync(keys, ct) :
            Task.FromResult(new DnsReadResult(DnsProviderStatus.Unauthorized, []));

    public async Task<DnsApplyResult> ApplyAsync(IReadOnlyList<DnsSetChange> changes, CancellationToken ct)
    {
        var allowed = changes.Where(Writable).ToArray();
        var applied = allowed.Length == 0 ? [] : (await inner.ApplyAsync(allowed, ct)).Changes;
        var next = 0;
        return new(changes.Select(x => Writable(x) ? applied[next++] : new(x.Key, DnsProviderStatus.Unauthorized)).ToArray());
    }

    private bool Writable(DnsSetChange change) => writable.Contains(change.Key.Type) && Owned(change.Key.Name) &&
        (change.Expected is null || change.Expected.Key == change.Key);

    // Conflicts are looked for with CNAME, and delegations with NS also between a domain and the zone.
    private bool Readable(DnsRecordKey key) => key.Type switch
    {
        DnsRecordType.Txt or DnsRecordType.Mx or DnsRecordType.Srv or DnsRecordType.Cname => Owned(key.Name),
        DnsRecordType.Ns => Owned(key.Name) || Name(key.Name) && key.Name != ZoneName && AtOrBelow(key.Name, ZoneName) &&
            domains.Any(x => AtOrBelow(x, key.Name)),
        _ => false
    };

    private bool Owned(string name) => Name(name) && domains.Any(x => AtOrBelow(name, x));

    private static bool AtOrBelow(string name, string parent) =>
        name == parent || name.EndsWith("." + parent, StringComparison.Ordinal);

    private static bool Name(string name) => name.Length is > 0 and <= 253 && name.Split('.').All(label =>
        label.Length is > 0 and <= 63 && label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_'));
}
