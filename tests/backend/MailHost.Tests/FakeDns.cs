using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>Scripted records: a name without any is NXDOMAIN, a name without the type asked has no data.</summary>
internal sealed class FakeDns : IDnsLookup
{
    private readonly Dictionary<(string, DnsRecordType), List<DnsAnswer>> records = [];
    public HashSet<(string, DnsRecordType)> Unavailable { get; } = [];

    public FakeDns Mx(string domain, int preference, string host) => Add(domain, DnsRecordType.Mx, new(host, 300, preference));
    public FakeDns A(string name, string address) => Add(name, DnsRecordType.A, new(address, 300));
    public FakeDns Aaaa(string name, string address) => Add(name, DnsRecordType.Aaaa, new(address, 300));
    public FakeDns Txt(string name, string value) => Add(name, DnsRecordType.Txt, new(value, 300));
    public FakeDns Ptr(string name, string host) => Add(name, DnsRecordType.Ptr, new(host, 300));

    public void Remove(string name, DnsRecordType type) => records.Remove((name, type));

    private FakeDns Add(string name, DnsRecordType type, DnsAnswer answer)
    {
        if (!records.TryGetValue((name, type), out var list)) records[(name, type)] = list = [];
        list.Add(answer);
        return this;
    }

    public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct)
    {
        DnsLookupResult Result(DnsLookupStatus status, IReadOnlyList<DnsAnswer> answers) => new(status, answers, name, false);
        if (Unavailable.Contains((name, type))) return Task.FromResult(Result(DnsLookupStatus.Unavailable, []));
        if (records.TryGetValue((name, type), out var found)) return Task.FromResult(Result(DnsLookupStatus.Ok, found.ToArray()));
        return Task.FromResult(Result(records.Keys.Any(x => x.Item1 == name) ? DnsLookupStatus.NoData : DnsLookupStatus.NxDomain, []));
    }
}
