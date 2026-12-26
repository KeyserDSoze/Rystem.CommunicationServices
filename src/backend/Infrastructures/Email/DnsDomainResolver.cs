using IPEndPoint = System.Net.IPEndPoint;
using DnsClient;
using DnsClient.Protocol;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class DnsDomainResolver : IDomainDns, IDnsLookup
{
    private const int MaximumCnameHops = 8;
    private readonly LookupClient client;
    // Asks for DNSSEC data whatever the policy, so that the resolver can report AD to IDnsLookup.
    private readonly LookupClient lookup;
    private readonly bool requireAuthenticatedData;

    public DnsDomainResolver() : this(() => new LookupClientOptions(), false) { }

    // Only application composition/tests choose a resolver, never an HTTP caller.
    public DnsDomainResolver(IPEndPoint resolver) : this(resolver, false) { }

    public DnsDomainResolver(IPEndPoint resolver, bool requireAuthenticatedData)
        : this(() => new LookupClientOptions(resolver), requireAuthenticatedData) { }

    private DnsDomainResolver(Func<LookupClientOptions> options, bool requireAuthenticatedData)
    {
        this.requireAuthenticatedData = requireAuthenticatedData;
        client = Client(options(), requireAuthenticatedData);
        lookup = Client(options(), true);
    }

    private static LookupClient Client(LookupClientOptions options, bool dnsSec)
    {
        options.UseCache = false;
        options.UseTcpFallback = true;
        options.RequestDnsSecRecords = dnsSec;
        options.Timeout = TimeSpan.FromSeconds(3);
        options.Retries = 0;
        options.ThrowDnsErrors = false;
        return new LookupClient(options);
    }

    public async Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var response = await client.QueryAsync(name + ".", QueryType.TXT, cancellationToken: timeout.Token);
            if (response.Header.ResultTruncated || (requireAuthenticatedData &&
                (!response.Header.IsAuthenticData || response.Header.IsCheckingDisabled))) return null;
            if (response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain) return [];
            if (response.HasError) return null;
            // Accept only TXT records at the requested owner name, not unrelated records or aliases.
            return response.Answers.OfType<TxtRecord>()
                .Where(record => string.Equals(record.DomainName.Value.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase))
                .Select(record => string.Concat(record.Text)).ToArray();
        }
        catch (DnsResponseException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    public async Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct)
    {
        var current = QueryName(name);
        var queryType = type switch
        {
            DnsRecordType.A => QueryType.A,
            DnsRecordType.Aaaa => QueryType.AAAA,
            DnsRecordType.Cname => QueryType.CNAME,
            DnsRecordType.Mx => QueryType.MX,
            DnsRecordType.Txt => QueryType.TXT,
            DnsRecordType.Ns => QueryType.NS,
            DnsRecordType.Ptr => QueryType.PTR,
            DnsRecordType.Srv => QueryType.SRV,
            _ => throw new NotSupportedException("This record type is not looked up yet.")
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var seen = new HashSet<string>(StringComparer.Ordinal) { current };
        var authenticated = true;
        DnsLookupResult Outcome(DnsLookupStatus status, IReadOnlyList<DnsAnswer>? answers = null) =>
            new(status, answers ?? [], current, status != DnsLookupStatus.Unavailable && authenticated);
        try
        {
            while (true)
            {
                var response = await lookup.QueryAsync(current + ".", queryType, cancellationToken: timeout.Token);
                var code = response.Header.ResponseCode;
                if (response.Header.ResultTruncated ||
                    code is not (DnsHeaderResponseCode.NoError or DnsHeaderResponseCode.NotExistentDomain))
                    return Outcome(DnsLookupStatus.Unavailable);
                authenticated &= response.Header.IsAuthenticData && !response.Header.IsCheckingDisabled;
                var followed = false;
                while (type != DnsRecordType.Cname &&
                    response.Answers.OfType<CNameRecord>().FirstOrDefault(x => Owner(x) == current) is { } alias)
                {
                    current = Plain(alias.CanonicalName.Value);
                    // A loop or a chain beyond the bound is a failure, not an absence.
                    if (seen.Count > MaximumCnameHops || !seen.Add(current)) return Outcome(DnsLookupStatus.Unavailable);
                    followed = true;
                }
                if (code == DnsHeaderResponseCode.NotExistentDomain) return Outcome(DnsLookupStatus.NxDomain);
                var answers = response.Answers.Where(x => Owner(x) == current)
                    .Select(x => Answer(x, type)).OfType<DnsAnswer>().ToArray();
                if (answers.Length > 0) return Outcome(DnsLookupStatus.Ok, answers);
                if (!followed) return Outcome(DnsLookupStatus.NoData);
                // The resolver sent the alias without the target's records: ask for them.
            }
        }
        catch (DnsResponseException) { return Outcome(DnsLookupStatus.Unavailable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Outcome(DnsLookupStatus.Unavailable); }
        // A CNAME target that cannot be asked for.
        catch (ArgumentException) { return Outcome(DnsLookupStatus.Unavailable); }
    }

    private static string Plain(string name) => name.Length > 1 ? name.TrimEnd('.').ToLowerInvariant() : name;

    private static string Owner(DnsResourceRecord record) => Plain(record.DomainName.Value);

    private static string QueryName(string name)
    {
        var plain = name.EndsWith('.') ? name[..^1] : name;
        if (plain.Length is 0 or > 253 || plain.Split('.').Any(label => label.Length is 0 or > 63 ||
            label.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            throw new ArgumentException("Not a DNS name.", nameof(name));
        return plain.ToLowerInvariant();
    }

    private static DnsAnswer? Answer(DnsResourceRecord record, DnsRecordType type)
    {
        var ttl = record.InitialTimeToLive;
        return (type, record) switch
        {
            (DnsRecordType.A, ARecord a) => new(a.Address.ToString(), ttl),
            (DnsRecordType.Aaaa, AaaaRecord a) => new(a.Address.ToString(), ttl),
            (DnsRecordType.Cname, CNameRecord c) => new(Plain(c.CanonicalName.Value), ttl),
            (DnsRecordType.Mx, MxRecord m) => new(Plain(m.Exchange.Value), ttl, m.Preference),
            (DnsRecordType.Txt, TxtRecord t) => new(string.Concat(t.Text), ttl),
            (DnsRecordType.Ns, NsRecord n) => new(Plain(n.NSDName.Value), ttl),
            (DnsRecordType.Ptr, PtrRecord p) => new(Plain(p.PtrDomainName.Value), ttl),
            (DnsRecordType.Srv, SrvRecord s) => new($"{s.Priority} {s.Weight} {s.Port} {Plain(s.Target.Value)}", ttl),
            _ => null
        };
    }
}
