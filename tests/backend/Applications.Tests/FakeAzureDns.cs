using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

namespace Rystem.CommunicationServices.Tests;

public sealed record FakeAzureRequest(string Method, Uri Uri, string? Bearer, string? IfMatch, string? IfNoneMatch, string Body);

public sealed class SyntheticTokenCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) =>
        new(FakeAzureDns.Token, DateTimeOffset.UtcNow.AddHours(1));
    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) =>
        ValueTask.FromResult(GetToken(context, ct));
}

/// <summary>A stateful stand-in for Azure Resource Manager and the two token endpoints, written from the
/// provider's REST reference. It is not evidence about the real service.</summary>
public sealed class FakeAzureDns : HttpMessageHandler, IZoneHarness
{
    public const string Token = "synthetic-access-token";
    public const string Subscription = "00000000-0000-4000-8000-000000000001";
    public const string ResourceGroup = "synthetic-dns";
    public static AzureDnsZoneId Id(string zone = "example.test") => new(Guid.Parse(Subscription), ResourceGroup, zone);

    private readonly string zone;
    private readonly IReadOnlyList<string> nameServers;
    private readonly Dictionary<(string Type, string Name), JsonObject> sets = [];
    private IDnsZoneProvider? provider;
    private ZoneFault? fault;
    private int etag;

    public FakeAzureDns(string zone = "example.test", IReadOnlyList<string>? nameServers = null)
    {
        this.zone = zone;
        this.nameServers = nameServers ?? ["ns1.provider.test"];
    }

    public List<FakeAzureRequest> Requests { get; } = [];
    /// <summary>Answers a request instead of the zone; null lets the zone answer.</summary>
    public Func<FakeAzureRequest, Task<HttpResponseMessage?>>? Intercept { get; set; }
    /// <summary>The client secret the token endpoint accepts.</summary>
    public string Secret { get; set; } = "synthetic-client-secret";

    public IDnsZoneProvider Provider => provider ??= new AzureDnsZoneProvider(Id(zone), new SyntheticTokenCredential(), this);
    public void Fail(ZoneFault value) => fault = value;

    public void SeedFixture(string type, string name, string file) => sets[(type, name)] =
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dns", "AzureDns", file)))!.AsObject();

    public JsonObject? Raw(string type, string name) => sets.GetValueOrDefault((type, name));

    public void Seed(DnsRecordKey key, int ttl, params string[] values)
    {
        var at = (Type(key.Type), Relative(key.Name));
        if (values.Length == 0) { sets.Remove(at); return; }
        var properties = new JsonObject { ["TTL"] = ttl, ["targetResource"] = new JsonObject() };
        switch (key.Type)
        {
            case DnsRecordType.Txt:
                properties["TXTRecords"] = new JsonArray(values.Select(x => (JsonNode)new JsonObject
                    { ["value"] = new JsonArray(x.Chunk(255).Select(c => (JsonNode)new string(c)).ToArray()) }).ToArray());
                break;
            case DnsRecordType.Mx:
                properties["MXRecords"] = new JsonArray(values.Select(x => (JsonNode)new JsonObject
                    { ["preference"] = int.Parse(x.Split(' ')[0]), ["exchange"] = x.Split(' ')[1] + "." }).ToArray());
                break;
            case DnsRecordType.Srv:
                properties["SRVRecords"] = new JsonArray(values.Select(x => x.Split(' ')).Select(x => (JsonNode)new JsonObject
                {
                    ["priority"] = int.Parse(x[0]), ["weight"] = int.Parse(x[1]), ["port"] = int.Parse(x[2]), ["target"] = x[3] + "."
                }).ToArray());
                break;
            case DnsRecordType.Cname:
                properties["CNAMERecord"] = new JsonObject { ["cname"] = values.Single() + "." };
                break;
            default: throw new NotSupportedException();
        }
        sets[at] = Set(at.Item1, at.Item2, properties);
    }

    public void SeedUnmanaged(DnsRecordKey key) => sets[(Type(key.Type), Relative(key.Name))] = Set(Type(key.Type), Relative(key.Name),
        new() { ["TTL"] = 300, ["targetResource"] = new JsonObject { ["id"] = "/subscriptions/" + Subscription + "/synthetic" } });

    public IReadOnlyList<string>? Values(DnsRecordKey key)
    {
        if (!sets.TryGetValue((Type(key.Type), Relative(key.Name)), out var set)) return null;
        var properties = set["properties"]!;
        return key.Type switch
        {
            DnsRecordType.Txt => properties["TXTRecords"]!.AsArray().Select(x =>
                string.Concat(x!["value"]!.AsArray().Select(v => v!.GetValue<string>()))).ToArray(),
            DnsRecordType.Mx => properties["MXRecords"]!.AsArray().Select(x =>
                x!["preference"]!.GetValue<int>() + " " + x["exchange"]!.GetValue<string>().TrimEnd('.')).ToArray(),
            DnsRecordType.Srv => properties["SRVRecords"]!.AsArray().Select(x => $"{x!["priority"]!.GetValue<int>()} " +
                $"{x["weight"]!.GetValue<int>()} {x["port"]!.GetValue<int>()} {x["target"]!.GetValue<string>().TrimEnd('.')}").ToArray(),
            _ => [properties["CNAMERecord"]!["cname"]!.GetValue<string>().TrimEnd('.')]
        };
    }

    private static string Type(DnsRecordType type) => type.ToString().ToUpperInvariant();
    private string Relative(string name) => name == zone ? "@" : name[..^(zone.Length + 1)];

    private JsonObject Set(string type, string name, JsonObject properties) => new()
    {
        ["id"] = $"/subscriptions/{Subscription}/resourceGroups/{ResourceGroup}/providers/Microsoft.Network/dnszones/{zone}/{type}/{name}",
        ["name"] = name, ["type"] = "Microsoft.Network/dnszones/" + type, ["etag"] = "etag-" + ++etag,
        ["properties"] = properties
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var seen = new FakeAzureRequest(request.Method.Method, request.RequestUri!, request.Headers.Authorization?.Parameter,
            Header(request, "If-Match")?.Trim('"'), Header(request, "If-None-Match"),
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        lock (Requests) Requests.Add(seen);
        if (Intercept is not null && await Intercept(seen).WaitAsync(ct) is { } intercepted) return intercepted;
        return seen.Uri.Host switch
        {
            "management.azure.com" when seen.Uri.Scheme == "https" => Manage(seen),
            "login.microsoftonline.com" => Login(seen),
            "169.254.169.254" => Json(HttpStatusCode.OK, new JsonObject
            {
                ["access_token"] = Token, ["expires_in"] = "3599", ["token_type"] = "Bearer",
                ["expires_on"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(),
                ["resource"] = "https://management.azure.com"
            }),
            _ => throw new HttpRequestException("Unexpected destination " + seen.Uri.Host)
        };
    }

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private HttpResponseMessage Login(FakeAzureRequest request)
    {
        var directory = request.Uri.AbsolutePath.Split('/')[1];
        if (request.Uri.AbsolutePath.EndsWith("/openid-configuration", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["authorization_endpoint"] = $"https://login.microsoftonline.com/{directory}/oauth2/v2.0/authorize",
                ["token_endpoint"] = $"https://login.microsoftonline.com/{directory}/oauth2/v2.0/token",
                ["issuer"] = $"https://login.microsoftonline.com/{directory}/v2.0"
            });
        if (!request.Body.Contains("client_secret=" + Uri.EscapeDataString(Secret), StringComparison.Ordinal))
            return Json(HttpStatusCode.Unauthorized, new JsonObject
                { ["error"] = "invalid_client", ["error_description"] = "AADSTS7000215: Invalid client secret provided." });
        return Json(HttpStatusCode.OK, new JsonObject
            { ["access_token"] = Token, ["expires_in"] = 3599, ["ext_expires_in"] = 3599, ["token_type"] = "Bearer" });
    }

    private HttpResponseMessage Manage(FakeAzureRequest request)
    {
        if (request.Bearer != Token) return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken");
        switch (fault)
        {
            case ZoneFault.Unauthorized: return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken");
            case ZoneFault.Forbidden: return Error(HttpStatusCode.Forbidden, "AuthorizationFailed");
            case ZoneFault.ZoneNotFound: return Error(HttpStatusCode.NotFound, "ResourceNotFound");
            case ZoneFault.RateLimited:
                var limited = Error((HttpStatusCode)429, "TooManyRequests");
                limited.Headers.Add("Retry-After", "30");
                return limited;
            case ZoneFault.ServerError: return Error(HttpStatusCode.InternalServerError, "InternalServerError");
        }
        var root = $"/subscriptions/{Subscription}/resourceGroups/{ResourceGroup}/providers/Microsoft.Network/dnsZones/{zone}";
        var path = Uri.UnescapeDataString(request.Uri.AbsolutePath);
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !request.Uri.Query.Contains("api-version=2018-05-01"))
            return Error(HttpStatusCode.NotFound, "ResourceNotFound");
        var rest = path[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length == 0)
            return request.Method == "GET" ? Json(HttpStatusCode.OK, new JsonObject
            {
                ["id"] = root, ["name"] = zone, ["type"] = "Microsoft.Network/dnszones", ["location"] = "global",
                ["properties"] = new JsonObject
                {
                    ["zoneType"] = "Public",
                    ["nameServers"] = new JsonArray(nameServers.Select(x => (JsonNode)(x + ".")).ToArray())
                }
            }) : Error(HttpStatusCode.MethodNotAllowed, "NotAllowed");
        if (rest.Length != 2) return Error(HttpStatusCode.NotFound, "ResourceNotFound");
        var key = (rest[0].ToUpperInvariant(), rest[1]);
        if (request.Method == "GET")
            return sets.TryGetValue(key, out var found) ? Json(HttpStatusCode.OK, found) : Error(HttpStatusCode.NotFound, "NotFound");
        if (fault == ZoneFault.ChangedBeforeWrite)
        {
            if (sets.TryGetValue(key, out var other)) other["etag"] = "etag-" + ++etag;
            else sets[key] = Set(key.Item1, key.Item2, new()
                { ["TTL"] = 300, ["TXTRecords"] = new JsonArray(new JsonObject { ["value"] = new JsonArray("somebody-else") }) });
        }
        var exists = sets.TryGetValue(key, out var current);
        if (request.IfNoneMatch == "*" && exists || request.IfMatch is { } match && (!exists || current!["etag"]!.GetValue<string>() != match))
            return Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
        if (request.Method == "DELETE") sets.Remove(key);
        else if (request.Method == "PUT")
        {
            var properties = JsonNode.Parse(request.Body)!["properties"]!.DeepClone().AsObject();
            sets[key] = Set(key.Item1, key.Item2, properties);
        }
        else return Error(HttpStatusCode.MethodNotAllowed, "NotAllowed");
        if (fault == ZoneFault.LostAnswerAfterWrite) throw new HttpRequestException("The connection was reset.");
        return request.Method == "DELETE" ? new(HttpStatusCode.OK) :
            Json(exists ? HttpStatusCode.OK : HttpStatusCode.Created, sets[key]);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
        { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = "Synthetic " + code } });

    // The provider under test does not own the transport; the harness releases nothing.
    protected override void Dispose(bool disposing) { }
}
