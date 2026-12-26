using System.Text;
using System.Xml.Linq;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Discovery;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class UserInvitationTests
{
    [Fact]
    public void An_invitation_code_is_random_and_only_its_digest_is_kept()
    {
        var created = UserInvitation.Create();
        var other = UserInvitation.Create();

        Assert.Matches("^rymi_[a-z2-7]{32}$", created.Code);
        Assert.NotEqual(created.Code, other.Code);
        Assert.Equal(32, created.Digest.Length);
        Assert.Equal(created.Digest, UserInvitation.Digest(created.Code));
        Assert.Equal(created.Digest, UserInvitation.Digest("  " + created.Code.ToUpperInvariant() + " "));
        Assert.DoesNotContain(created.Code, created.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rymi_abc")]
    [InlineData("rym_abcdefgh234567abcdefgh234567abcdefgh")]
    [InlineData("rymi_abcdefgh234567abcdefgh23456700001")]
    public void Anything_else_is_not_a_code(string? value) => Assert.Null(UserInvitation.Digest(value));
}

public sealed class IdentityProviderSettingsTests
{
    private static IdentityProviderSettings Valid => new(" Contoso ID ", "https://id.contoso.example/tenant/v2.0", "web-client",
        ["api://mail"], "mail.access", ["RS256", "ES256"], false, true);

    [Fact]
    public void Tokens_whose_audience_is_the_pages_client_need_a_scope()
    {
        // The page's ID token has that audience: without a scope it would pass as a mail program's token.
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Audiences = ["api://mail", "web-client"], RequiredScope = null }));
        Assert.NotNull(IdentityProviderSettings.Normalize(Valid with { Audiences = ["web-client"] }));
        Assert.NotNull(IdentityProviderSettings.Normalize(Valid with { RequiredScope = null }));
    }

    [Fact]
    public void Settings_are_trimmed_and_an_empty_algorithm_list_means_rs256()
    {
        var normal = IdentityProviderSettings.Normalize(Valid with { Algorithms = [], RequiredScope = " " });

        Assert.NotNull(normal);
        Assert.Equal(("Contoso ID", "https://id.contoso.example/tenant/v2.0"), (normal.Name, normal.Issuer));
        Assert.Equal(["RS256"], normal.Algorithms);
        Assert.Null(normal.RequiredScope);
    }

    [Fact]
    public void A_web_client_or_an_audience_is_enough()
    {
        Assert.NotNull(IdentityProviderSettings.Normalize(Valid with { ClientId = null }));
        Assert.NotNull(IdentityProviderSettings.Normalize(Valid with { Audiences = [] }));
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Audiences = [], ClientId = "" }));
    }

    [Theory]
    [InlineData("http://id.contoso.example")]
    [InlineData("https://user@id.contoso.example")]
    [InlineData("https://id.contoso.example/?a=1")]
    [InlineData("https://id.contoso.example/#x")]
    [InlineData("id.contoso.example")]
    [InlineData("ftp://id.contoso.example")]
    public void Only_a_plain_https_issuer_is_accepted(string issuer) =>
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Issuer = issuer }));

    [Theory]
    [InlineData("none")]
    [InlineData("HS256")]
    [InlineData("rs256")]
    public void Only_asymmetric_algorithms_are_accepted(string algorithm) =>
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Algorithms = [algorithm] }));

    [Fact]
    public void Lists_and_texts_are_bounded()
    {
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Audiences = Enumerable.Range(0, 11).Select(x => "a" + x).ToArray() }));
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Name = "" }));
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Name = new string('a', 101) }));
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { ClientId = new string('a', 256) }));
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { RequiredScope = "two words" }));
        Assert.Null(IdentityProviderSettings.Normalize(Valid with { Audiences = ["x\ny"] }));
    }
}

public sealed class ClientDiscoveryTests
{
    private static readonly ClientServers Servers = new("imap.platform.test", "smtp.platform.test");

    [Fact]
    public void Autoconfig_names_the_tls_servers_and_the_address_as_user_name()
    {
        var xml = XDocument.Parse(ClientDiscovery.Autoconfig("mail.test", Servers));

        Assert.Equal("clientConfig", xml.Root!.Name.LocalName);
        var provider = xml.Root.Element("emailProvider")!;
        Assert.Equal("mail.test", provider.Element("domain")!.Value);
        var incoming = provider.Element("incomingServer")!;
        Assert.Equal(("imap", "imap.platform.test", "993", "SSL", "%EMAILADDRESS%", "password-cleartext"),
            (incoming.Attribute("type")!.Value, incoming.Element("hostname")!.Value, incoming.Element("port")!.Value,
                incoming.Element("socketType")!.Value, incoming.Element("username")!.Value, incoming.Element("authentication")!.Value));
        var outgoing = provider.Elements("outgoingServer").ToArray();
        Assert.Equal([("smtp.platform.test", "465", "SSL"), ("smtp.platform.test", "587", "STARTTLS")],
            outgoing.Select(x => (x.Element("hostname")!.Value, x.Element("port")!.Value, x.Element("socketType")!.Value)));
    }

    private static byte[] Request(string address) => Encoding.UTF8.GetBytes($"""
        <?xml version="1.0" encoding="utf-8"?>
        <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006">
          <Request><EMailAddress>{address}</EMailAddress>
          <AcceptableResponseSchema>http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a</AcceptableResponseSchema></Request>
        </Autodiscover>
        """);

    [Fact]
    public void Autodiscover_reads_the_address_and_answers_with_the_tls_servers()
    {
        Assert.Equal("anna@mail.test", ClientDiscovery.RequestedAddress(Request("anna@mail.test")));

        var xml = XDocument.Parse(ClientDiscovery.Autodiscover("anna@mail.test", Servers));

        XNamespace ns = "http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a";
        var protocols = xml.Descendants(ns + "Protocol").ToArray();
        Assert.Equal([("IMAP", "imap.platform.test", "993", "on", "anna@mail.test"), ("SMTP", "smtp.platform.test", "465", "on", "anna@mail.test")],
            protocols.Select(x => (x.Element(ns + "Type")!.Value, x.Element(ns + "Server")!.Value, x.Element(ns + "Port")!.Value,
                x.Element(ns + "SSL")!.Value, x.Element(ns + "LoginName")!.Value)));
        Assert.DoesNotContain("password", ClientDiscovery.Autodiscover("anna@mail.test", Servers), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ErrorCode", ClientDiscovery.AutodiscoverError());
    }

    [Theory]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE a [<!ENTITY x SYSTEM "file:///etc/passwd">]><Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006"><Request><EMailAddress>&x;</EMailAddress></Request></Autodiscover>""")]
    [InlineData("<Autodiscover><Request><EMailAddress>anna@mail.test</EMailAddress></Request></Autodiscover>")]
    [InlineData("not xml")]
    [InlineData("")]
    public void Autodiscover_refuses_doctypes_entities_and_anything_else(string body) =>
        Assert.Null(ClientDiscovery.RequestedAddress(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void Autodiscover_requests_are_bounded()
    {
        var oversized = Request("anna@mail.test").Concat(Enumerable.Repeat((byte)' ', ClientDiscovery.MaximumRequestBytes)).ToArray();

        Assert.Null(ClientDiscovery.RequestedAddress(oversized));
    }
}

public sealed class AccessNoticeKindTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 25, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Every_new_way_in_is_told_in_english_and_italian()
    {
        var invitation = AccessNotice.InvitationCreated(At, At.AddDays(3));
        var invited = AccessNotice.SelfIssued("Phone", MailScopes.Imap, At, null, invited: true);
        var signedIn = AccessNotice.SelfIssued("Phone", MailScopes.Imap | MailScopes.Smtp, At, At.AddDays(30), invited: false);
        var linked = AccessNotice.IdentityLinked("https://id.contoso.example", At, byAdministrator: true);

        Assert.Contains("one-time code", invitation.Text);
        Assert.Contains("codice monouso", invitation.Text);
        Assert.Contains("2026-12-28 10:30 UTC", invitation.Text);
        // A new code ends the old one and its session, not the app passwords already made with it.
        Assert.Contains("stay until they are revoked", invitation.Text);
        Assert.Contains("restano finché non vengono revocate", invitation.Text);
        Assert.Contains("invitation code", invited.Text);
        Assert.Contains("codice di invito", invited.Text);
        Assert.Contains("identity provider", signedIn.Text);
        Assert.Contains("provider di identità", signedIn.Text);
        Assert.Contains("\"Phone\"", signedIn.Text);
        Assert.Contains("https://id.contoso.example", linked.Text);
        Assert.Contains("amministratore", linked.Text);
        foreach (var notice in new[] { invitation, invited, signedIn, linked })
        {
            Assert.Contains(" / ", notice.Subject);
            Assert.Contains("----", notice.Text);
        }
    }
}
