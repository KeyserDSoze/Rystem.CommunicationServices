using System.Net;
using System.Text.Json.Nodes;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.Cloudflare;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Cloudflare's v4 API for one zone: zone details, record listing and the atomic batch.</summary>
public sealed class FakeCloudflare : FakeProviderHttp, IZoneHarness
{
    public const string ZoneId = "023e105f4ecef8ad9ca31a8372d0c353";
    public const string Token = "cfut_SyntheticTokenSyntheticTokenSynthetic0123456789";
    private readonly IReadOnlyList<string> nameServers;
    private int identifier;
    private IDnsZoneProvider? provider;

    public string Zone { get; }
    /// <summary>What Cloudflare reports for the zone ID.</summary>
    public string ReportedName { get; set; }
    public List<JsonObject> Records { get; } = [];

    public FakeCloudflare(string zone = "example.test", IReadOnlyList<string>? nameServers = null)
    {
        Zone = ReportedName = zone;
        this.nameServers = nameServers ?? ["ns1.provider.test", "ns2.provider.test"];
    }

    public IDnsZoneProvider Provider => provider ??= new CloudflareDnsZoneProvider(Parsed, Token, this);
    public CloudflareZone Parsed => CloudflareZone.Parse($"cloudflare/{ZoneId}/{Zone}")!;

    public void Seed(DnsRecordKey key, int ttl, params string[] values)
    {
        var type = key.Type.ToString().ToUpperInvariant();
        Records.RemoveAll(x => Text(x, "name") == key.Name && Text(x, "type") == type);
        foreach (var value in values)
        {
            var record = Record(type, key.Name, ttl);
            if (key.Type == DnsRecordType.Mx)
            {
                record["priority"] = int.Parse(value.Split(' ')[0]);
                record["content"] = value.Split(' ')[1];
            }
            else if (key.Type == DnsRecordType.Srv)
            {
                var parts = value.Split(' ');
                Service(record, int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), parts[3]);
            }
            else record["content"] = key.Type == DnsRecordType.Txt ? Quote(value) : value;
            Records.Add(record);
        }
    }

    public void SeedUnmanaged(DnsRecordKey key)
    {
        Seed(key, 300, "managed-by-email-routing");
        Records[^1]["meta"] = new JsonObject { ["read_only"] = true };
    }

    public IReadOnlyList<string>? Values(DnsRecordKey key)
    {
        var values = Records.Where(x => Text(x, "name") == key.Name && Text(x, "type") == key.Type.ToString().ToUpperInvariant())
            .Select(x => key.Type == DnsRecordType.Mx ? x["priority"]!.GetValue<int>() + " " + Text(x, "content")
                : key.Type == DnsRecordType.Srv ? $"{x["data"]!["priority"]} {x["data"]!["weight"]} {x["data"]!["port"]} {x["data"]!["target"]}"
                : key.Type == DnsRecordType.Txt ? Unquote(Text(x, "content")) : Text(x, "content")).ToArray();
        return values.Length == 0 ? null : values;
    }

    // An SRV record is given as its parts; the content Cloudflare shows is made from them.
    private static void Service(JsonObject record, int priority, int weight, int port, string target)
    {
        record["priority"] = priority;
        record["content"] = $"{weight}\t{port}\t{target}";
        record["data"] = new JsonObject { ["priority"] = priority, ["weight"] = weight, ["port"] = port, ["target"] = target };
    }

    private static string Text(JsonObject record, string name) => record[name]!.GetValue<string>();

    private JsonObject Record(string type, string name, int ttl) => new()
    {
        ["id"] = (++identifier).ToString("x32"), ["type"] = type, ["name"] = name, ["ttl"] = ttl, ["proxied"] = false,
        ["meta"] = new JsonObject(), ["created_on"] = "2026-01-01T00:00:00Z", ["modified_on"] = "2026-01-01T00:00:00Z"
    };

    private static JsonObject Envelope(JsonNode? result) => new()
        { ["success"] = true, ["errors"] = new JsonArray(), ["messages"] = new JsonArray(), ["result"] = result };

    public static HttpResponseMessage Error(HttpStatusCode status, int code) => Json(status, new JsonObject
    {
        ["success"] = false, ["messages"] = new JsonArray(), ["result"] = null,
        ["errors"] = new JsonArray(new JsonObject { ["code"] = code, ["message"] = "Synthetic " + code })
    });

    protected override HttpResponseMessage Answer(SeenRequest request)
    {
        if (request.Uri.Scheme != "https" || request.Uri.Host != "api.cloudflare.com")
            throw new HttpRequestException("Unexpected destination " + request.Uri.Host);
        if (request.Authorization != "Bearer " + Token) return Error(HttpStatusCode.Unauthorized, 10000);
        switch (Fault)
        {
            case ZoneFault.Unauthorized: return Error(HttpStatusCode.Unauthorized, 10000);
            case ZoneFault.Forbidden: return Error(HttpStatusCode.Forbidden, 9109);
            case ZoneFault.ZoneNotFound: return Error(HttpStatusCode.NotFound, 7003);
            case ZoneFault.RateLimited: return Error((HttpStatusCode)429, 971);
            case ZoneFault.ServerError: return Error(HttpStatusCode.InternalServerError, 1000);
        }
        var root = "/client/v4/zones/" + ZoneId;
        var path = request.Uri.AbsolutePath;
        if (request.Method == "GET" && path == root)
            return Json(HttpStatusCode.OK, Envelope(new JsonObject
            {
                ["id"] = ZoneId, ["name"] = ReportedName, ["status"] = "active",
                ["name_servers"] = new JsonArray(nameServers.Select(x => (JsonNode)x).ToArray())
            }));
        if (request.Method == "GET" && path == root + "/dns_records")
        {
            var query = Query(request.Uri);
            var found = Records.Where(x => (!query.TryGetValue("name.exact", out var name) || Text(x, "name") == name) &&
                (!query.TryGetValue("type", out var type) || Text(x, "type") == type)).ToArray();
            var size = int.Parse(query.GetValueOrDefault("per_page", "100"));
            var page = int.Parse(query.GetValueOrDefault("page", "1"));
            var body = Envelope(new JsonArray(found.Skip((page - 1) * size).Take(size).Select(x => (JsonNode)x.DeepClone()).ToArray()));
            body["result_info"] = new JsonObject
                { ["page"] = page, ["per_page"] = size, ["total_count"] = found.Length, ["total_pages"] = (found.Length + size - 1) / size };
            return Json(HttpStatusCode.OK, body);
        }
        if (request.Method == "POST" && path == root + "/dns_records/batch") return Batch(JsonNode.Parse(request.Body)!);
        return Error(HttpStatusCode.NotFound, 7000);
    }

    private HttpResponseMessage Batch(JsonNode body)
    {
        if (Fault == ZoneFault.ChangedBeforeWrite)
        {
            var post = body["posts"]?.AsArray().FirstOrDefault();
            var first = body["deletes"]?.AsArray().FirstOrDefault();
            var old = first is null ? null : Records.FirstOrDefault(x => Text(x, "id") == first["id"]!.GetValue<string>());
            var name = old is null ? post!["name"]!.GetValue<string>() : Text(old, "name");
            var type = old is null ? post!["type"]!.GetValue<string>() : Text(old, "type");
            Seed(new(name, Enum.Parse<DnsRecordType>(type, true)), 300, "somebody-else");
        }
        // All or nothing: every deletion and creation is checked before anything changes.
        var removed = new List<JsonObject>();
        foreach (var delete in body["deletes"]?.AsArray() ?? [])
        {
            var found = Records.FirstOrDefault(x => Text(x, "id") == delete!["id"]!.GetValue<string>());
            if (found is null) return Error(HttpStatusCode.BadRequest, 81044);
            removed.Add(found);
        }
        var added = new List<JsonObject>();
        foreach (var post in body["posts"]?.AsArray() ?? [])
        {
            var record = Record(post!["type"]!.GetValue<string>(), post["name"]!.GetValue<string>(), post["ttl"]!.GetValue<int>());
            if (post["type"]!.GetValue<string>() == "SRV")
            {
                if (post["data"] is not { } data) return Error(HttpStatusCode.BadRequest, 9106);
                Service(record, data["priority"]!.GetValue<int>(), data["weight"]!.GetValue<int>(), data["port"]!.GetValue<int>(),
                    data["target"]!.GetValue<string>());
            }
            else
            {
                record["content"] = post["content"]!.GetValue<string>();
                if (post["priority"] is { } priority) record["priority"] = priority.GetValue<int>();
            }
            if (Records.Except(removed).Any(x => Text(x, "name") == Text(record, "name") && Text(x, "type") == Text(record, "type") &&
                    Text(x, "content") == Text(record, "content")))
                return Error(HttpStatusCode.BadRequest, 81058);
            added.Add(record);
        }
        foreach (var record in removed) Records.Remove(record);
        Records.AddRange(added);
        if (Fault == ZoneFault.LostAnswerAfterWrite) throw new HttpRequestException("The connection was reset.");
        return Json(HttpStatusCode.OK, Envelope(new JsonObject
        {
            ["deletes"] = new JsonArray(removed.Select(x => (JsonNode)x.DeepClone()).ToArray()),
            ["posts"] = new JsonArray(added.Select(x => (JsonNode)x.DeepClone()).ToArray())
        }));
    }
}
