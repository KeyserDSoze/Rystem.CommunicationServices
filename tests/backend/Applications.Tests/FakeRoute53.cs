using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.Route53;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The Route 53 REST API for one hosted zone: zone details, record listing and change batches.</summary>
public sealed class FakeRoute53 : FakeProviderHttp, IZoneHarness
{
    public const string ZoneId = "Z0EXAMPLE1234567";
    public const string KeyId = "AKIAEXAMPLEEXAMPLE00";
    public const string SecretKey = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";
    public static readonly XNamespace Ns = "https://route53.amazonaws.com/doc/2013-04-01/";
    private readonly IReadOnlyList<string> nameServers;
    private IDnsZoneProvider? provider;

    public string Zone { get; }
    public string ReportedName { get; set; }
    public bool Private { get; set; }
    public sealed record RecordSet(int Ttl, IReadOnlyList<string> Raw, string? SetIdentifier = null, string? Alias = null);
    public SortedDictionary<(string Name, string Type), RecordSet> Sets { get; } = [];

    public FakeRoute53(string zone = "example.test", IReadOnlyList<string>? nameServers = null)
    {
        Zone = ReportedName = zone;
        this.nameServers = nameServers ?? ["ns1.provider.test", "ns2.provider.test"];
    }

    public IDnsZoneProvider Provider => provider ??= new Route53DnsZoneProvider(Parsed, KeyId, SecretKey, this);
    public Route53Zone Parsed => Route53Zone.Parse($"route53/{ZoneId}/{Zone}")!;

    private static (string, string) At(DnsRecordKey key) => (key.Name + ".", key.Type.ToString().ToUpperInvariant());

    public void Seed(DnsRecordKey key, int ttl, params string[] values)
    {
        if (values.Length == 0) { Sets.Remove(At(key)); return; }
        Sets[At(key)] = new(ttl, values.Select(x => key.Type == DnsRecordType.Txt ? Quote(x) : x + ".").ToArray());
    }

    public void SeedUnmanaged(DnsRecordKey key) => Sets[At(key)] = new(300, [Quote("weighted")], "blue");

    public IReadOnlyList<string>? Values(DnsRecordKey key) => !Sets.TryGetValue(At(key), out var set) ? null
        : set.Raw.Select(x => key.Type == DnsRecordType.Txt ? Unquote(x) : x.TrimEnd('.')).ToArray();

    public static HttpResponseMessage Error(HttpStatusCode status, string code) => Xml(status,
        $"<?xml version=\"1.0\"?><ErrorResponse xmlns=\"{Ns}\"><Error><Type>Sender</Type><Code>{code}</Code>" +
        "<Message>Synthetic</Message></Error><RequestId>synthetic</RequestId></ErrorResponse>");

    protected override HttpResponseMessage Answer(SeenRequest request)
    {
        if (request.Uri.Scheme != "https" || request.Uri.Host != "route53.amazonaws.com")
            throw new HttpRequestException("Unexpected destination " + request.Uri.Host);
        if (!Regex.IsMatch(request.Authorization, $@"\AAWS4-HMAC-SHA256 Credential={KeyId}/\d{{8}}/us-east-1/route53/aws4_request, " +
                @"SignedHeaders=host;x-amz-date, Signature=[0-9a-f]{64}\z"))
            return Error(HttpStatusCode.Forbidden, "SignatureDoesNotMatch");
        switch (Fault)
        {
            case ZoneFault.Unauthorized: return Error(HttpStatusCode.Forbidden, "InvalidClientTokenId");
            case ZoneFault.Forbidden: return Error(HttpStatusCode.Forbidden, "AccessDenied");
            case ZoneFault.ZoneNotFound: return Error(HttpStatusCode.NotFound, "NoSuchHostedZone");
            case ZoneFault.RateLimited: return Error(HttpStatusCode.BadRequest, "Throttling");
            case ZoneFault.ServerError: return Error(HttpStatusCode.InternalServerError, "InternalError");
        }
        var root = "/2013-04-01/hostedzone/" + ZoneId;
        var path = request.Uri.AbsolutePath;
        if (request.Method == "GET" && path == root)
            return Xml(HttpStatusCode.OK, new XElement(Ns + "GetHostedZoneResponse",
                new XElement(Ns + "HostedZone", new XElement(Ns + "Id", "/hostedzone/" + ZoneId),
                    new XElement(Ns + "Name", ReportedName + "."),
                    new XElement(Ns + "Config", new XElement(Ns + "PrivateZone", Private ? "true" : "false"))),
                new XElement(Ns + "DelegationSet", new XElement(Ns + "NameServers",
                    nameServers.Select(x => new XElement(Ns + "NameServer", x))))).ToString());
        if (request.Method == "GET" && path == root + "/rrset") return List(Query(request.Uri));
        if (request.Method == "POST" && path == root + "/rrset/") return Change(XDocument.Parse(request.Body).Root!);
        return Error(HttpStatusCode.BadRequest, "InvalidInput");
    }

    // Like the service: the listing starts at the name and type asked for and goes on to whatever follows.
    private HttpResponseMessage List(Dictionary<string, string> query)
    {
        var start = (query["name"], query["type"]);
        var found = Sets.Where(x => Comparer<(string, string)>.Default.Compare(x.Key, start) >= 0)
            .Take(int.Parse(query["maxitems"])).ToArray();
        return Xml(HttpStatusCode.OK, new XElement(Ns + "ListResourceRecordSetsResponse",
            new XElement(Ns + "ResourceRecordSets", found.Select(x => Element(x.Key, x.Value))),
            new XElement(Ns + "IsTruncated", "false")).ToString());
    }

    private static XElement Element((string Name, string Type) at, RecordSet set) => new(Ns + "ResourceRecordSet",
        new XElement(Ns + "Name", at.Name), new XElement(Ns + "Type", at.Type),
        set.SetIdentifier is null ? null : new XElement(Ns + "SetIdentifier", set.SetIdentifier),
        set.SetIdentifier is null ? null : new XElement(Ns + "Weight", 10),
        set.Alias is null ? new XElement(Ns + "TTL", set.Ttl) : null,
        set.Alias is null
            ? new XElement(Ns + "ResourceRecords", set.Raw.Select(x => new XElement(Ns + "ResourceRecord", new XElement(Ns + "Value", x))))
            : new XElement(Ns + "AliasTarget", new XElement(Ns + "HostedZoneId", "Z2FDTNDATAQYW2"),
                new XElement(Ns + "DNSName", set.Alias), new XElement(Ns + "EvaluateTargetHealth", "false")));

    private HttpResponseMessage Change(XElement body)
    {
        var changes = body.Element(Ns + "ChangeBatch")!.Element(Ns + "Changes")!.Elements(Ns + "Change").Select(x =>
        {
            var set = x.Element(Ns + "ResourceRecordSet")!;
            return (Action: x.Element(Ns + "Action")!.Value,
                At: (set.Element(Ns + "Name")!.Value, set.Element(Ns + "Type")!.Value),
                Ttl: int.Parse(set.Element(Ns + "TTL")!.Value),
                Raw: set.Element(Ns + "ResourceRecords")!.Elements().Select(r => r.Element(Ns + "Value")!.Value).ToArray());
        }).ToArray();
        if (Fault == ZoneFault.ChangedBeforeWrite)
            Sets[changes[0].At] = new(300, [changes[0].At.Item2 == "TXT" ? Quote("somebody-else") : "10 somebody-else."]);
        var next = new Dictionary<(string, string), RecordSet?>();
        foreach (var change in changes)
        {
            var current = next.TryGetValue(change.At, out var pending) ? pending : Sets.GetValueOrDefault(change.At);
            if (change.Action == "DELETE" && current is not null && current.SetIdentifier is null && current.Ttl == change.Ttl &&
                current.Raw.Order(StringComparer.Ordinal).SequenceEqual(change.Raw.Order(StringComparer.Ordinal)))
                next[change.At] = null;
            else if (change.Action == "CREATE" && current is null) next[change.At] = new(change.Ttl, change.Raw);
            else return Xml(HttpStatusCode.BadRequest, $"<?xml version=\"1.0\"?><InvalidChangeBatch xmlns=\"{Ns}\">" +
                "<Messages><Message>Synthetic</Message></Messages><RequestId>synthetic</RequestId></InvalidChangeBatch>");
        }
        foreach (var (at, set) in next)
            if (set is null) Sets.Remove(at); else Sets[at] = set;
        if (Fault == ZoneFault.LostAnswerAfterWrite) throw new HttpRequestException("The connection was reset.");
        return Xml(HttpStatusCode.OK, new XElement(Ns + "ChangeResourceRecordSetsResponse", new XElement(Ns + "ChangeInfo",
            new XElement(Ns + "Id", "/change/C2682N5HXP0BZ4"), new XElement(Ns + "Status", "PENDING"),
            new XElement(Ns + "SubmittedAt", "2026-01-01T00:00:00.000Z"))).ToString());
    }
}
