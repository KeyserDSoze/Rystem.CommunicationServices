using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Business.Mail.Dns;

namespace Rystem.CommunicationServices.Tests;

/// <summary>A zone held in memory, behaving as the provider contract requires.</summary>
public sealed class InMemoryDnsZoneProvider(string zone, IReadOnlyList<string> nameServers) : IDnsZoneProvider, IZoneHarness
{
    private readonly Dictionary<DnsRecordKey, DnsRecordSet> sets = [];
    private ZoneFault? fault;
    private int version;

    public IDnsZoneProvider Provider => this;
    public string ZoneName => zone;
    /// <summary>Every write attempted, for tests that prove nothing was written.</summary>
    public List<DnsSetChange> Writes { get; } = [];
    /// <summary>Every key asked for.</summary>
    public List<DnsRecordKey> Reads { get; } = [];
    public void Dispose() { }

    public void Seed(DnsRecordKey key, int ttl, params string[] values)
    {
        if (values.Length == 0) sets.Remove(key);
        else sets[key] = new(key, ttl, values, "v" + ++version);
    }
    public void SeedUnmanaged(DnsRecordKey key) => sets[key] = new(key, 300, [], "v" + ++version, true);
    public IReadOnlyList<string>? Values(DnsRecordKey key) => sets.GetValueOrDefault(key)?.Values;
    public void Fail(ZoneFault value) => fault = value;
    /// <summary>Ends an injected failure.</summary>
    public void Recover() => fault = null;

    public Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct)
    {
        var status = Failure();
        return Task.FromResult(new DnsZoneInfo(status, status == DnsProviderStatus.Success ? nameServers : []));
    }

    public Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct)
    {
        Reads.AddRange(keys);
        var status = Failure();
        return Task.FromResult(new DnsReadResult(status, status != DnsProviderStatus.Success ? [] :
            keys.Distinct().Where(sets.ContainsKey).Select(x => sets[x]).ToArray()));
    }

    public Task<DnsApplyResult> ApplyAsync(IReadOnlyList<DnsSetChange> changes, CancellationToken ct) =>
        Task.FromResult(new DnsApplyResult(changes.Select(x => new DnsChangeResult(x.Key, Apply(x))).ToArray()));

    private DnsProviderStatus Apply(DnsSetChange change)
    {
        var status = Failure();
        if (status != DnsProviderStatus.Success) return status;
        var current = sets.GetValueOrDefault(change.Key);
        if (current?.Unmanaged == true || current?.Version != change.Expected?.Version) return DnsProviderStatus.Conflict;
        if (fault == ZoneFault.ChangedBeforeWrite)
        {
            Seed(change.Key, current?.Ttl ?? 300, [.. current?.Values ?? [], "somebody-else"]);
            return DnsProviderStatus.Conflict;
        }
        Writes.Add(change);
        var comparer = DnsPlanner.Comparer(change.Key.Type);
        var values = (current?.Values ?? []).Except(change.Remove, comparer).Union(change.Add, comparer).ToArray();
        Seed(change.Key, current?.Ttl ?? change.Ttl, values);
        return fault == ZoneFault.LostAnswerAfterWrite ? DnsProviderStatus.Uncertain : DnsProviderStatus.Success;
    }

    private DnsProviderStatus Failure() => fault switch
    {
        ZoneFault.Unauthorized or ZoneFault.Forbidden => DnsProviderStatus.Unauthorized,
        ZoneFault.ZoneNotFound => DnsProviderStatus.ZoneNotFound,
        ZoneFault.RateLimited => DnsProviderStatus.RateLimited,
        ZoneFault.ServerError => DnsProviderStatus.Unavailable,
        _ => DnsProviderStatus.Success
    };
}
