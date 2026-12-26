using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Tokens of an organization's identity provider (009-FR-004, FR-006, AC-02).</summary>
public sealed class TenantTokenValidatorTests
{
    private readonly FakeIdentityProvider provider = new();
    private readonly TestClock clock = new();

    private OidcProviderClient Client => client ??= new(provider, clock);
    private OidcProviderClient? client;

    private TokenProvider Settings(string[]? algorithms = null, string? scope = "mail.access", string[]? audiences = null,
        string? issuer = null) => new(Guid.NewGuid(), Guid.NewGuid(), issuer ?? provider.Issuer, "web-client",
        audiences ?? ["api://mail"], scope, algorithms ?? ["RS256"]);

    private Task<TokenResult> ValidateAsync(string token, TokenProvider? settings = null) =>
        Client.ValidateAccessTokenAsync(settings ?? Settings(), token, default);

    private DateTimeOffset Now => clock.GetUtcNow();

    [Fact]
    public async Task A_good_token_names_the_subject_and_when_it_ends()
    {
        var result = await ValidateAsync(provider.Token(now: Now, lifetime: TimeSpan.FromMinutes(5),
            claims: new() { ["email"] = "anna@mail.test", ["email_verified"] = true }));

        Assert.Equal(TokenOutcome.Valid, result.Outcome);
        Assert.Equal(("subject-anna", "anna@mail.test", true), (result.Identity!.Subject, result.Identity.Email, result.Identity.EmailVerified));
        Assert.InRange((result.Identity.Expires - Now).TotalMinutes, 4.9, 5.1);
    }

    [Fact]
    public async Task An_elliptic_key_and_a_scope_list_are_accepted_when_configured()
    {
        var token = provider.Token(algorithm: "ES256", kid: "key-1-ec", now: Now,
            claims: new() { ["scp"] = "", ["scope"] = new[] { "profile", "mail.access" } });

        Assert.Equal(TokenOutcome.Valid, (await ValidateAsync(token, Settings(["ES256"]))).Outcome);
    }

    [Theory]
    [InlineData("audience")]
    [InlineData("issuer")]
    [InlineData("expired")]
    [InlineData("not-yet")]
    [InlineData("scope")]
    [InlineData("algorithm")]
    [InlineData("signature")]
    [InlineData("unsigned")]
    [InlineData("symmetric")]
    [InlineData("subject")]
    [InlineData("long-subject")]
    [InlineData("oversized")]
    [InlineData("garbage")]
    public async Task Anything_that_does_not_match_is_refused(string fault)
    {
        var token = fault switch
        {
            "audience" => provider.Token(audience: "api://other", now: Now),
            "issuer" => provider.Token(issuer: "https://id.fabrikam.test/v2.0", now: Now),
            "expired" => provider.Token(now: Now.AddHours(-1)),
            "not-yet" => provider.Token(now: Now, notBefore: TimeSpan.FromMinutes(5)),
            "scope" => provider.Token(now: Now, claims: new() { ["scp"] = "mail.accessx openid" }),
            "algorithm" => provider.Token(algorithm: "ES256", kid: "key-1-ec", now: Now),
            "signature" => Tamper(provider.Token(now: Now)),
            "unsigned" => Unsigned(provider),
            "symmetric" => Symmetric(provider),
            "subject" => provider.Token(subject: "", now: Now),
            "long-subject" => provider.Token(subject: new string('a', 256), now: Now),
            "oversized" => provider.Token(now: Now, claims: new() { ["groups"] = new string('a', 9000) }),
            _ => "not.a.token"
        };

        var result = await ValidateAsync(token);

        Assert.Equal(TokenOutcome.Invalid, result.Outcome);
        Assert.Null(result.Identity);
    }

    private static string Tamper(string token)
    {
        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1])).Replace("subject-anna", "subject-boss");
        return parts[0] + "." + Base64UrlEncoder.Encode(payload) + "." + parts[2];
    }

    private static string Unsigned(FakeIdentityProvider provider)
    {
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + Base64UrlEncoder.Encode(
            $"{{\"iss\":\"{provider.Issuer}\",\"aud\":\"api://mail\",\"sub\":\"subject-anna\",\"scp\":\"mail.access\",\"exp\":{expires}}}") + ".";
    }

    private static string Symmetric(FakeIdentityProvider provider)
    {
        // An attacker signs with the public key as if it were a shared secret.
        var key = new SymmetricSecurityKey(new byte[64]) { KeyId = provider.Kid };
        return new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = provider.Issuer, Audience = "api://mail", Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object> { ["sub"] = "subject-anna", ["scp"] = "mail.access" },
            SigningCredentials = new(key, "HS256")
        });
    }

    [Fact]
    public async Task The_provider_is_read_once_and_an_unknown_key_refreshes_it_at_most_every_five_minutes()
    {
        Assert.Equal(TokenOutcome.Valid, (await ValidateAsync(provider.Token(now: Now))).Outcome);
        Assert.Equal(TokenOutcome.Valid, (await ValidateAsync(provider.Token(now: Now))).Outcome);
        Assert.Equal(2, provider.Requests.Count);

        for (var i = 0; i < 5; i++)
            Assert.Equal(TokenOutcome.Invalid, (await ValidateAsync(provider.Token(now: Now, kid: "unknown-" + i))).Outcome);
        Assert.Equal(2, provider.Requests.Count);

        // The provider rotated its keys.
        clock.Advance(TimeSpan.FromMinutes(6));
        provider.Kid = "key-2";
        Assert.Equal(TokenOutcome.Valid, (await ValidateAsync(provider.Token(now: Now))).Outcome);
        Assert.Equal(4, provider.Requests.Count);
    }

    [Fact]
    public async Task A_provider_that_cannot_be_read_is_unavailable_and_not_asked_again_at_once()
    {
        provider.Down = true;

        Assert.Equal(TokenOutcome.Unavailable, (await ValidateAsync(provider.Token(now: Now))).Outcome);
        Assert.Equal(TokenOutcome.Unavailable, (await ValidateAsync(provider.Token(now: Now))).Outcome);
        Assert.Single(provider.Requests);

        provider.Down = false;
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(TokenOutcome.Valid, (await ValidateAsync(provider.Token(now: Now))).Outcome);
    }

    [Fact]
    public async Task A_visitor_who_leaves_does_not_make_the_provider_unavailable_to_others()
    {
        using var gone = new CancellationTokenSource();
        provider.Received = gone.Cancel;
        try { await Client.DiscoverAsync(provider.Issuer, gone.Token); }
        catch (OperationCanceledException) { }
        provider.Received = null;

        Assert.NotNull(await Client.DiscoverAsync(provider.Issuer, default));
    }

    [Fact]
    public async Task The_pages_own_ID_token_is_no_mail_token_without_a_scope()
    {
        var token = provider.Token(audience: "web-client", now: Now);

        Assert.Equal(TokenOutcome.Invalid, (await ValidateAsync(token, Settings(scope: null, audiences: ["web-client"]))).Outcome);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("http-keys")]
    [InlineData("large")]
    public async Task Discovery_that_lies_or_is_too_large_is_refused(string fault)
    {
        if (fault == "issuer") provider.MetadataIssuer = "https://id.fabrikam.test/v2.0";
        else if (fault == "http-keys") provider.JwksUri = "http://id.contoso.test/keys";
        else provider.Padding = OidcProviderClient.MaximumResponseBytes;

        Assert.Equal(TokenOutcome.Unavailable, (await ValidateAsync(provider.Token(now: Now))).Outcome);
        Assert.Null(await Client.DiscoverAsync(provider.Issuer, default));
    }

    [Theory]
    [InlineData("http://id.contoso.test/v2.0")]
    [InlineData("https://id.contoso.test:25/v2.0")]
    [InlineData("https://user@id.contoso.test/v2.0")]
    public async Task Only_https_on_a_web_port_is_fetched(string issuer)
    {
        Assert.Null(await Client.DiscoverAsync(issuer, default));
        Assert.Empty(provider.Requests);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("93.184.215.14,192.168.1.1")]
    public async Task A_name_with_a_private_address_is_never_connected_to(string addresses)
    {
        using var listener = Listen(out var port);
        var resolver = new FakeHostResolver();
        resolver.Records["id.rebound.test"] = addresses.Split(',');
        var guarded = OidcProviderClient.Create(resolver, [], TimeProvider.System);

        Assert.Null(await guarded.DiscoverAsync($"https://id.rebound.test:8443/v2.0", default));
        Assert.Null(await guarded.DiscoverAsync($"https://127.0.0.1:8443/v2.0", default));
        Assert.False(listener.Pending(), "A connection reached a private address.");
    }

    [Fact]
    public async Task The_operator_may_allow_a_private_provider_by_name()
    {
        using var listener = Listen(out var port);
        var resolver = new FakeHostResolver();
        resolver.Records["id.lab.test"] = ["127.0.0.1"];
        var guarded = OidcProviderClient.Create(resolver, ["id.lab.test"], TimeProvider.System);

        var connected = listener.AcceptTcpClientAsync();
        var discovery = guarded.DiscoverAsync($"https://id.lab.test:{port}/v2.0", default);

        using var peer = await connected.WaitAsync(TimeSpan.FromSeconds(5));
        peer.Close();
        Assert.Null(await discovery);
    }

    private static TcpListener Listen(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }
}
