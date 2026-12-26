using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A synthetic identity provider behind an HTTP handler: discovery, keys, the code exchange and tokens it
/// signs. No real provider is ever contacted.</summary>
public sealed class FakeIdentityProvider : HttpMessageHandler
{
    private static readonly RSA Rsa = RSA.Create(2048);
    private static readonly ECDsa Ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Dictionary<string, (string Token, string Challenge, string Redirect)> codes = new();

    public string Issuer { get; init; } = "https://id.contoso.test/v2.0";
    public string Kid { get; set; } = "key-1";
    public List<string> Requests { get; } = [];
    public bool Down { get; set; }
    public string? MetadataIssuer { get; set; }
    public string? JwksUri { get; set; }
    public int Padding { get; set; }
    /// <summary>Runs as each request arrives.</summary>
    public Action? Received { get; set; }

    public string Root => new Uri(Issuer).GetLeftPart(UriPartial.Authority);

    private static SigningCredentials Signing(string algorithm, string kid)
    {
        SecurityKey key = algorithm.StartsWith("ES", StringComparison.Ordinal) ? new ECDsaSecurityKey(Ec)
            : new RsaSecurityKey(Rsa);
        key.KeyId = kid;
        return new(key, algorithm);
    }

    public string Token(string subject = "subject-anna", string audience = "api://mail", string algorithm = "RS256",
        TimeSpan? lifetime = null, DateTimeOffset? now = null, string? issuer = null, string? kid = null,
        Dictionary<string, object>? claims = null, TimeSpan? notBefore = null)
    {
        var at = (now ?? DateTimeOffset.UtcNow).UtcDateTime;
        var all = new Dictionary<string, object> { ["sub"] = subject, ["scp"] = "openid mail.access" };
        foreach (var (name, value) in claims ?? []) all[name] = value;
        foreach (var name in all.Where(x => x.Value is "").Select(x => x.Key).ToArray()) all.Remove(name);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer, Audience = audience, Claims = all,
            IssuedAt = at, NotBefore = at + (notBefore ?? TimeSpan.Zero), Expires = at + (lifetime ?? TimeSpan.FromMinutes(10)),
            SigningCredentials = Signing(algorithm, kid ?? Kid)
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    /// <summary>Plays the browser at the authorization endpoint: the code the provider would send back.</summary>
    public string Authorize(string authorizationUrl, string subject = "subject-anna", Dictionary<string, object>? claims = null,
        string? nonce = null)
    {
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(authorizationUrl).Query);
        var all = new Dictionary<string, object>(claims ?? []) { ["nonce"] = nonce ?? query["nonce"]! };
        var code = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16));
        codes[code] = (Token(subject, query["client_id"]!, claims: all), query["code_challenge"]!, query["redirect_uri"]!);
        return code;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request.Method + " " + request.RequestUri);
        Received?.Invoke();
        ct.ThrowIfCancellationRequested();
        if (Down) throw new HttpRequestException("down");
        var url = request.RequestUri!.ToString();
        if (url == Issuer.TrimEnd('/') + "/.well-known/openid-configuration")
            return Json(new
            {
                issuer = MetadataIssuer ?? Issuer, jwks_uri = JwksUri ?? Root + "/keys",
                authorization_endpoint = Root + "/authorize", token_endpoint = Root + "/token",
                padding = new string('x', Padding)
            });
        if (url == (JwksUri ?? Root + "/keys"))
        {
            var rsa = Rsa.ExportParameters(false);
            var ec = Ec.ExportParameters(false);
            return Json(new
            {
                keys = new object[]
                {
                    new { kty = "RSA", use = "sig", kid = Kid, n = Base64UrlEncoder.Encode(rsa.Modulus!), e = Base64UrlEncoder.Encode(rsa.Exponent!) },
                    new { kty = "EC", use = "sig", kid = Kid + "-ec", crv = "P-256", x = Base64UrlEncoder.Encode(ec.Q.X!), y = Base64UrlEncoder.Encode(ec.Q.Y!) }
                }
            });
        }
        if (url == Root + "/token" && request.Method == HttpMethod.Post)
        {
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            if (form["grant_type"] != "authorization_code" || !codes.Remove(form["code"] ?? "", out var issued) ||
                form["redirect_uri"] != issued.Redirect ||
                Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? ""))) != issued.Challenge)
                return new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\"}") };
            return Json(new { token_type = "Bearer", id_token = issued.Token, access_token = "unused" });
        }
        return new(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
