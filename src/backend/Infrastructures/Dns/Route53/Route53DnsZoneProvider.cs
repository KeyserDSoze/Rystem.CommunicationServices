using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns.Route53;

/// <summary>A public Route 53 hosted zone, written as <c>route53/{hosted zone ID}/{zone name}</c>.</summary>
public sealed partial record Route53Zone(string HostedZoneId, string ZoneName)
{
    [GeneratedRegex(@"\Aroute53/(?<id>[A-Z0-9]{1,32})/(?<zone>[A-Za-z0-9._-]{3,253})\z")]
    private static partial Regex Format();

    public static Route53Zone? Parse(string? value)
    {
        var match = value is null ? null : Format().Match(value);
        return match is { Success: true } && ZoneText.Zone(match.Groups["zone"].Value) is { } zone
            ? new(match.Groups["id"].Value, zone) : null;
    }

    public override string ToString() => $"route53/{HostedZoneId}/{ZoneName}";
}

/// <summary>The Route 53 REST API with an access key limited to one hosted zone. A change batch is atomic: the set
/// is deleted with exactly what was read and created again, so it fails whenever the set changed in between. Values
/// that stay are sent back byte for byte.</summary>
public sealed class Route53DnsZoneProvider : HttpDnsZoneProvider<Route53DnsZoneProvider.Source>
{
    private static readonly XNamespace Ns = "https://route53.amazonaws.com/doc/2013-04-01/";
    private readonly string url;
    private readonly string keyId;
    private readonly string secret;
    private readonly TimeProvider clock;

    public Route53DnsZoneProvider(Route53Zone zone, string accessKeyId, string secretAccessKey, HttpMessageHandler transport,
        TimeProvider? clock = null, TimeSpan? deadline = null) : base(zone.ZoneName, transport, deadline)
    {
        url = "https://route53.amazonaws.com/2013-04-01/hostedzone/" + zone.HostedZoneId;
        (keyId, secret, this.clock) = (accessKeyId, secretAccessKey, clock ?? TimeProvider.System);
    }

    /// <param name="Raw">The values exactly as Route 53 holds them, in the order of <paramref name="Values"/>.</param>
    public sealed record Source(int Ttl, IReadOnlyList<string> Raw, IReadOnlyList<string> Values);

    private protected override Task AuthorizeAsync(HttpRequestMessage request, byte[] body, CancellationToken ct)
    {
        AwsSignature.Sign(request, body, keyId, secret, clock.GetUtcNow());
        return Task.CompletedTask;
    }

    private protected override DnsProviderStatus? Refused(int status, string body)
    {
        var code = Code(body);
        if (code is "Throttling" or "PriorRequestNotComplete" || status == 429) return DnsProviderStatus.RateLimited;
        return status switch
        {
            401 or 403 => DnsProviderStatus.Unauthorized,
            404 => DnsProviderStatus.ZoneNotFound,
            >= 500 => null,
            _ => code == "InvalidChangeBatch" ? DnsProviderStatus.Conflict : DnsProviderStatus.Unavailable
        };
    }

    // Errors come as ErrorResponse/Error/Code, and a rejected batch as its own document.
    private static string? Code(string body)
    {
        try
        {
            var root = Parse(body);
            return root.Descendants(Ns + "Code").FirstOrDefault()?.Value ?? root.Name.LocalName;
        }
        catch (XmlException) { return null; }
    }

    private static XElement Parse(string body)
    {
        using var reader = XmlReader.Create(new StringReader(body),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader).Root!;
    }

    private static XElement Required(XElement parent, string name) =>
        parent.Element(Ns + name) ?? throw new FormatException("The answer lacks an element.");

    private protected override async Task<IReadOnlyList<string>> ZoneAsync(CancellationToken ct)
    {
        var root = Parse(await SendAsync(HttpMethod.Get, url, ct));
        var hosted = Required(root, "HostedZone");
        if (ZoneText.Name(Required(hosted, "Name").Value) != ZoneName ||
            hosted.Element(Ns + "Config")?.Element(Ns + "PrivateZone")?.Value == "true")
            throw new DnsRefusal(DnsProviderStatus.ZoneNotFound);
        return Required(Required(root, "DelegationSet"), "NameServers").Elements(Ns + "NameServer")
            .Select(x => ZoneText.Name(x.Value)).ToArray();
    }

    private protected override async Task<Found?> FindAsync(DnsRecordKey key, CancellationToken ct)
    {
        var type = Type(key.Type);
        var root = Parse(await SendAsync(HttpMethod.Get,
            $"{url}/rrset?maxitems=1&name={Uri.EscapeDataString(key.Name + ".")}&type={type}", ct));
        // The listing starts at the name and type asked for: whatever it returns first may be a later record.
        var set = Required(root, "ResourceRecordSets").Elements(Ns + "ResourceRecordSet").FirstOrDefault();
        if (set is null || ZoneText.Name(Required(set, "Name").Value) != key.Name || Required(set, "Type").Value != type)
            return null;
        var raw = set.Element(Ns + "ResourceRecords")?.Elements(Ns + "ResourceRecord")
            .Select(x => Required(x, "Value").Value).ToArray() ?? [];
        var values = raw.Select(x => Value(key.Type, x)).ToArray();
        var ttl = (int?)set.Element(Ns + "TTL") ?? 0;
        var unmanaged = set.Element(Ns + "AliasTarget") is not null || set.Element(Ns + "SetIdentifier") is not null;
        return new(new(key, ttl, values, ttl + "\n" + string.Join('\n', raw.Order(StringComparer.Ordinal)), unmanaged),
            new(ttl, raw, values));
    }

    private static string Value(DnsRecordType type, string raw) => type switch
    {
        DnsRecordType.Txt => ZoneText.Unquote(raw, 8),
        DnsRecordType.Mx => raw.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var preference, var exchange]
            ? ZoneText.Mx(preference, exchange) : raw,
        DnsRecordType.Srv => ZoneText.Srv(raw),
        _ => ZoneText.Name(raw)
    };

    private protected override async Task WriteAsync(DnsSetChange change, Found? current, CancellationToken ct)
    {
        var source = current?.Source;
        var next = (source?.Raw ?? []).Zip(source?.Values ?? [])
            .Where(x => !ZoneText.Holds(change.Remove, change.Key.Type, x.Second)).Select(x => x.First).ToList();
        next.AddRange(change.Add.Where(x => !ZoneText.Holds(source?.Values ?? [], change.Key.Type, x))
            .Select(x => change.Key.Type == DnsRecordType.Txt ? ZoneText.Quote(x, 8) : x + "."));
        XElement Change(string action, int ttl, IEnumerable<string> values) => new(Ns + "Change",
            new XElement(Ns + "Action", action),
            new XElement(Ns + "ResourceRecordSet", new XElement(Ns + "Name", change.Key.Name + "."),
                new XElement(Ns + "Type", Type(change.Key.Type)), new XElement(Ns + "TTL", ttl),
                new XElement(Ns + "ResourceRecords",
                    values.Select(x => new XElement(Ns + "ResourceRecord", new XElement(Ns + "Value", x))))));
        var changes = new List<XElement>(2);
        if (source is not null) changes.Add(Change("DELETE", source.Ttl, source.Raw));
        if (next.Count > 0) changes.Add(Change("CREATE", source?.Ttl ?? change.Ttl, next));
        if (changes.Count == 0) return;
        var body = new XElement(Ns + "ChangeResourceRecordSetsRequest",
            new XElement(Ns + "ChangeBatch", new XElement(Ns + "Changes", changes)));
        await SendAsync(HttpMethod.Post, url + "/rrset/", ct, Encoding.UTF8.GetBytes(body.ToString()), "text/xml");
    }

    private static string Type(DnsRecordType type) => type.ToString().ToUpperInvariant();
}
