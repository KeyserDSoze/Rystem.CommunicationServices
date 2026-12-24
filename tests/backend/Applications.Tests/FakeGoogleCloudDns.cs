using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.GoogleCloudDns;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Google's token endpoint and the Cloud DNS v1 API for one managed zone.</summary>
public sealed class FakeGoogleCloudDns : FakeProviderHttp, IZoneHarness
{
    public const string Project = "example-project-1";
    public const string ManagedZone = "example-zone";
    public const string Email = "dns-writer@example-project-1.iam.gserviceaccount.com";
    public const string Token = "ya29.synthetic-access-token";
    private static readonly Lazy<RSA> Key = new(() => RSA.Create(2048));
    private readonly IReadOnlyList<string> nameServers;
    private IDnsZoneProvider? provider;

    public string Zone { get; }
    public string ReportedName { get; set; }
    public string Visibility { get; set; } = "public";
    public Dictionary<(string Name, string Type), JsonObject> Sets { get; } = [];
    public List<JsonObject> Claims { get; } = [];

    public FakeGoogleCloudDns(string zone = "example.test", IReadOnlyList<string>? nameServers = null)
    {
        Zone = ReportedName = zone;
        this.nameServers = nameServers ?? ["ns1.provider.test", "ns2.provider.test"];
    }

    public static string PrivateKey => Key.Value.ExportPkcs8PrivateKeyPem();

    /// <summary>A key file as the console downloads it, with a token address the platform must not follow.</summary>
    public static string KeyFile(string? privateKey = null, string type = "service_account") => new JsonObject
    {
        ["type"] = type, ["project_id"] = Project, ["private_key_id"] = "0123456789abcdef0123456789abcdef01234567",
        ["private_key"] = privateKey ?? PrivateKey, ["client_email"] = Email, ["client_id"] = "123456789012345678901",
        ["auth_uri"] = "https://accounts.google.com/o/oauth2/auth", ["token_uri"] = "https://attacker.example/token",
        ["universe_domain"] = "googleapis.com"
    }.ToJsonString();

    public IDnsZoneProvider Provider => provider ??=
        new GoogleCloudDnsZoneProvider(Parsed, GoogleServiceAccount.FromKeyFile(KeyFile())!, this);
    public GoogleCloudDnsZone Parsed => GoogleCloudDnsZone.Parse($"google/{Project}/{ManagedZone}/{Zone}")!;

    private static (string, string) At(DnsRecordKey key) => (key.Name + ".", key.Type.ToString().ToUpperInvariant());

    private static JsonObject Set((string Name, string Type) at, int ttl, IEnumerable<string> raw) => new()
    {
        ["kind"] = "dns#resourceRecordSet", ["name"] = at.Name, ["type"] = at.Type, ["ttl"] = ttl,
        ["rrdatas"] = new JsonArray(raw.Select(x => (JsonNode)x).ToArray())
    };

    public void Seed(DnsRecordKey key, int ttl, params string[] values)
    {
        if (values.Length == 0) { Sets.Remove(At(key)); return; }
        Sets[At(key)] = Set(At(key), ttl, values.Select(x => key.Type == DnsRecordType.Txt ? Quote(x) : x + "."));
    }

    public void SeedUnmanaged(DnsRecordKey key) => Sets[At(key)] = new()
    {
        ["kind"] = "dns#resourceRecordSet", ["name"] = key.Name + ".", ["type"] = key.Type.ToString().ToUpperInvariant(),
        ["ttl"] = 300, ["routingPolicy"] = new JsonObject { ["wrr"] = new JsonObject { ["items"] = new JsonArray() } }
    };

    public IReadOnlyList<string>? Values(DnsRecordKey key) => !Sets.TryGetValue(At(key), out var set) ? null
        : set["rrdatas"]!.AsArray().Select(x => x!.GetValue<string>())
            .Select(x => key.Type == DnsRecordType.Txt ? Unquote(x) : x.TrimEnd('.')).ToArray();

    public static HttpResponseMessage Error(HttpStatusCode status, string reason) => Json(status, new JsonObject
    {
        ["error"] = new JsonObject
        {
            ["code"] = (int)status, ["message"] = "Synthetic " + reason,
            ["errors"] = new JsonArray(new JsonObject { ["reason"] = reason, ["message"] = "Synthetic " + reason })
        }
    });

    private static byte[] Decode(string value) => Convert.FromBase64String(
        value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));

    private HttpResponseMessage SignIn(SeenRequest request)
    {
        var form = request.Body.Split('&').Select(x => x.Split('=', 2))
            .ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1]));
        if (form["grant_type"] != "urn:ietf:params:oauth:grant-type:jwt-bearer")
            return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "unsupported_grant_type" });
        var parts = form["assertion"].Split('.');
        var header = JsonNode.Parse(Decode(parts[0]))!.AsObject();
        var claims = JsonNode.Parse(Decode(parts[1]))!.AsObject();
        Claims.Add(claims);
        if (header["alg"]!.GetValue<string>() != "RS256" || !Key.Value.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) ||
            claims["iss"]!.GetValue<string>() != Email)
            return Json(HttpStatusCode.BadRequest, new JsonObject
                { ["error"] = "invalid_grant", ["error_description"] = "Invalid JWT Signature." });
        return Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = Token, ["expires_in"] = 3599, ["token_type"] = "Bearer" });
    }

    protected override HttpResponseMessage Answer(SeenRequest request)
    {
        if (request.Uri.Scheme != "https") throw new HttpRequestException("Unexpected scheme.");
        if (request.Uri.AbsoluteUri == "https://oauth2.googleapis.com/token") return SignIn(request);
        if (request.Uri.Host != "dns.googleapis.com") throw new HttpRequestException("Unexpected destination " + request.Uri.Host);
        if (request.Authorization != "Bearer " + Token) return Error(HttpStatusCode.Unauthorized, "authError");
        switch (Fault)
        {
            case ZoneFault.Unauthorized: return Error(HttpStatusCode.Unauthorized, "authError");
            case ZoneFault.Forbidden: return Error(HttpStatusCode.Forbidden, "forbidden");
            case ZoneFault.ZoneNotFound: return Error(HttpStatusCode.NotFound, "notFound");
            case ZoneFault.RateLimited: return Error(HttpStatusCode.Forbidden, "rateLimitExceeded");
            case ZoneFault.ServerError: return Error(HttpStatusCode.InternalServerError, "backendError");
        }
        var root = $"/dns/v1/projects/{Project}/managedZones/{ManagedZone}";
        var path = request.Uri.AbsolutePath;
        if (request.Method == "GET" && path == root)
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["kind"] = "dns#managedZone", ["name"] = ManagedZone, ["dnsName"] = ReportedName + ".", ["visibility"] = Visibility,
                ["nameServers"] = new JsonArray(nameServers.Select(x => (JsonNode)(x + ".")).ToArray())
            });
        if (request.Method == "GET" && path == root + "/rrsets")
        {
            var query = Query(request.Uri);
            var found = Sets.Where(x => x.Key == (query["name"], query["type"])).Select(x => (JsonNode)x.Value.DeepClone()).ToArray();
            return Json(HttpStatusCode.OK, new JsonObject { ["kind"] = "dns#resourceRecordSetsListResponse", ["rrsets"] = new JsonArray(found) });
        }
        if (request.Method == "POST" && path == root + "/changes") return Change(JsonNode.Parse(request.Body)!);
        return Error(HttpStatusCode.NotFound, "notFound");
    }

    private HttpResponseMessage Change(JsonNode body)
    {
        static (string, string) Key(JsonNode set) => (set["name"]!.GetValue<string>(), set["type"]!.GetValue<string>());
        var additions = body["additions"]?.AsArray().Select(x => x!.AsObject()).ToArray() ?? [];
        var deletions = body["deletions"]?.AsArray().Select(x => x!.AsObject()).ToArray() ?? [];
        if (Fault == ZoneFault.ChangedBeforeWrite)
        {
            var at = Key(deletions.Concat(additions).First());
            Sets[at] = Set(at, 300, [at.Item2 == "TXT" ? Quote("somebody-else") : "10 somebody-else."]);
        }
        foreach (var deletion in deletions)
            if (!Sets.TryGetValue(Key(deletion), out var current) || current["ttl"]!.GetValue<int>() != deletion["ttl"]!.GetValue<int>() ||
                !JsonNode.DeepEquals(current["rrdatas"], deletion["rrdatas"]))
                return Error(HttpStatusCode.PreconditionFailed, "conditionNotMet");
        foreach (var addition in additions)
            if (Sets.ContainsKey(Key(addition)) && !deletions.Any(x => Key(x) == Key(addition)))
                return Error(HttpStatusCode.Conflict, "alreadyExists");
        foreach (var deletion in deletions) Sets.Remove(Key(deletion));
        foreach (var addition in additions) Sets[Key(addition)] = addition.DeepClone().AsObject();
        if (Fault == ZoneFault.LostAnswerAfterWrite) throw new HttpRequestException("The connection was reset.");
        var answer = body.DeepClone().AsObject();
        answer["kind"] = "dns#change";
        answer["id"] = "1";
        answer["status"] = "pending";
        return Json(HttpStatusCode.OK, answer);
    }
}
