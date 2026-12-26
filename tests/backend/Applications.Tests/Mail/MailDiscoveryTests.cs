using System.Net;
using System.Text;
using System.Xml.Linq;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Automatic settings of mail programs, served beside the mail settings page without any sign-in (009-FR-027):
/// Mozilla autoconfig and Outlook Autodiscover. An answer depends on the domain only, never on the account.</summary>
public sealed class MailDiscoveryTests : UserPageFixture
{
    private const string Autoconfig = "/.well-known/autoconfig/mail/config-v1.1.xml";

    private static StringContent Request(string address, string prefix = "") => new(prefix + $"""
        <Autodiscover xmlns="http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006">
          <Request><EMailAddress>{address}</EMailAddress>
          <AcceptableResponseSchema>http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a</AcceptableResponseSchema>
          </Request>
        </Autodiscover>
        """, Encoding.UTF8, "text/xml");

    private HttpClient Program() => host.CreateClient(new() { BaseAddress = new Uri(UserBrowser.Origin), HandleCookies = false });

    private static IEnumerable<string> Values(XDocument document, string name) =>
        document.Descendants().Where(x => x.Name.LocalName == name).Select(x => x.Value);

    [Theory]
    [InlineData(Autoconfig)]
    [InlineData("/mail/config-v1.1.xml")]
    public async Task Thunderbird_is_told_the_TLS_servers_of_a_mail_domain_whoever_asks(string path)
    {
        await using var _ = await StartAsync();
        var client = Program();
        var answers = new List<string>();
        foreach (var address in new[] { Address, "nobody@MAIL.test" })
        {
            using var response = await client.GetAsync($"{path}?emailaddress={Uri.EscapeDataString(address)}");
            Assert.Equal((HttpStatusCode.OK, "text/xml"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
            answers.Add(await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(answers[0], answers[1]);
        var document = XDocument.Parse(answers[0]);
        Assert.Equal(["imap.platform.test", "smtp.platform.test", "smtp.platform.test"], Values(document, "hostname"));
        Assert.Equal(["993", "465", "587"], Values(document, "port"));
        Assert.Equal("mail.test", Values(document, "domain").Single());
    }

    [Theory]
    [InlineData("anna@unknown.test")]
    [InlineData("anna@no-mail.test")]
    [InlineData("not-an-address")]
    [InlineData(null)]
    [InlineData("off")]
    [InlineData("inactive")]
    public async Task Thunderbird_gets_nothing_for_any_other_domain(string? address)
    {
        await using var _ = await StartAsync();
        // A verified sending domain with no mailbox on it.
        await lab.DomainAsync(tenant, "no-mail.test");
        if (address == "off") await lab.ExecuteAsync("UPDATE email_domains SET enabled = false, verified_until = NULL");
        if (address == "inactive") await lab.ExecuteAsync("UPDATE tenants SET active = false");
        if (address is "off" or "inactive") address = Address;

        using var response = await Program().GetAsync(address is null ? Autoconfig : $"{Autoconfig}?emailaddress={address}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/autodiscover/autodiscover.xml")]
    [InlineData("/Autodiscover/Autodiscover.xml")]
    public async Task Outlook_is_told_the_TLS_servers_and_to_sign_in_with_the_address(string path)
    {
        await using var _ = await StartAsync();

        using var response = await Program().PostAsync(path, Request(Address));

        Assert.Equal((HttpStatusCode.OK, "text/xml"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["IMAP", "SMTP"], Values(document, "Type"));
        Assert.Equal(["imap.platform.test", "smtp.platform.test"], Values(document, "Server"));
        Assert.Equal([Address, Address], Values(document, "LoginName"));
    }

    [Theory]
    [InlineData("anna@unknown.test", "")]
    [InlineData("anna@mail.test", "<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///etc/passwd\">]>")]
    [InlineData("", "")]
    public async Task Outlook_gets_the_same_error_for_anything_else(string address, string prefix)
    {
        await using var _ = await StartAsync();

        using var response = await Program().PostAsync("/autodiscover/autodiscover.xml", Request(address, prefix));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("600", Values(document, "ErrorCode").Single());
        Assert.Empty(Values(document, "Server"));
    }

    [Fact]
    public async Task An_oversized_request_is_refused()
    {
        await using var _ = await StartAsync();

        using var response = await Program().PostAsync("/autodiscover/autodiscover.xml",
            new StringContent(new string(' ', 8192), Encoding.UTF8, "text/xml"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Nothing_is_answered_where_the_page_is_off()
    {
        await using var _ = await StartAsync(new() { ["MailUser:Enabled"] = "false", ["MailUser:PublicUrl"] = null });

        using var read = await Program().GetAsync($"{Autoconfig}?emailaddress={Address}");
        using var posted = await Program().PostAsync("/autodiscover/autodiscover.xml", Request(Address));

        Assert.NotEqual(HttpStatusCode.OK, read.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, posted.StatusCode);
    }
}
