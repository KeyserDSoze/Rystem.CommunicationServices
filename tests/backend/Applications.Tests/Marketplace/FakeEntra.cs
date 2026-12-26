using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>A multi-tenant identity provider shaped like Microsoft Entra ID v2.0: one authorize and token endpoint for
/// every tenant, one issuer for each.</summary>
public sealed class FakeEntra : HttpMessageHandler
{
    public const string Authority = "https://login.entra.test";
    public const string AuthorizeEndpoint = Authority + "/organizations/oauth2/v2.0/authorize";
    public const string TokenEndpoint = Authority + "/organizations/oauth2/v2.0/token";
    public const string IssuerTemplate = Authority + "/{tenantid}/v2.0";
    private static readonly RSA Key = RSA.Create(2048), OtherKey = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, (Func<string> Token, string Challenge, string RedirectUri)> codes = new();

    public ConcurrentQueue<IReadOnlyDictionary<string, string>> TokenRequests { get; } = new();

    /// <summary>What the next tokens say differently from a correct one; a null value removes the claim.</summary>
    public Dictionary<string, object?> Changes { get; } = new();

    public bool SignWithAnotherKey { get; set; }

    /// <summary>The visitor signed in at the authorization address the portal gave: returns the code.</summary>
    public string Consent(Uri authorization, Guid tenant, Guid user, params string[] methods)
    {
        var query = Query(authorization.Query);
        var claims = new Dictionary<string, object?>
        {
            ["tid"] = tenant.ToString(), ["oid"] = user.ToString(), ["sub"] = "pairwise-" + user.ToString("N"),
            ["nonce"] = query["nonce"], ["preferred_username"] = "Jane.Doe@contoso.test", ["ver"] = "2.0",
            ["amr"] = methods.Length == 0 ? null : methods, ["aud"] = query["client_id"],
            ["iss"] = IssuerTemplate.Replace("{tenantid}", tenant.ToString())
        };
        foreach (var (name, value) in Changes) claims[name] = value;
        var code = "code-" + Guid.NewGuid().ToString("N");
        var other = SignWithAnotherKey;
        codes[code] = (() => Sign(claims, other), query["code_challenge"], query["redirect_uri"]);
        return code;
    }

    public static Dictionary<string, string> Query(string query) => query.TrimStart('?').Split('&')
        .Select(x => x.Split('=', 2)).ToDictionary(x => Uri.UnescapeDataString(x[0]), x => Uri.UnescapeDataString(x[1]));

    private static string Sign(Dictionary<string, object?> claims, bool otherKey)
    {
        var now = DateTime.UtcNow;
        var expired = claims.TryGetValue("expired", out var flag) && flag is true;
        var payload = claims.Where(x => x.Value is not null && x.Key != "expired").ToDictionary(x => x.Key, x => x.Value!);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = payload, NotBefore = now.AddHours(-2), IssuedAt = now.AddHours(-2),
            Expires = expired ? now.AddHours(-1) : now.AddHours(1),
            SigningCredentials = new(new RsaSecurityKey(otherKey ? OtherKey : Key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256)
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
        {
            var issuer = request.RequestUri.AbsoluteUri[..^"/.well-known/openid-configuration".Length];
            return Json(new
            {
                issuer, jwks_uri = Authority + "/keys", authorization_endpoint = AuthorizeEndpoint,
                token_endpoint = TokenEndpoint
            });
        }
        if (path == "/keys")
        {
            var parameters = Key.ExportParameters(false);
            return Json(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA", use = "sig", kid = "k1", n = Base64UrlEncoder.Encode(parameters.Modulus),
                        e = Base64UrlEncoder.Encode(parameters.Exponent)
                    }
                }
            });
        }
        if (request.Method != HttpMethod.Post || request.RequestUri.AbsoluteUri != TokenEndpoint)
            return new(HttpStatusCode.NotFound);
        var form = Query((await request.Content!.ReadAsStringAsync(ct)).Replace('+', ' '));
        TokenRequests.Enqueue(form);
        if (!codes.TryRemove(form["code"], out var issued) || form["redirect_uri"] != issued.RedirectUri ||
            Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))) != issued.Challenge)
            return new(HttpStatusCode.BadRequest);
        return Json(new { id_token = issued.Token(), token_type = "Bearer" });
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
