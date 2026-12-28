using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Which destinations an endpoint may have (003-FR-017).</summary>
public sealed class WebhookUrlRulesTests
{
    [Theory]
    [InlineData("https://hooks.example.com", "https://hooks.example.com/")]
    [InlineData("HTTPS://Hooks.Example.COM/a/b?c=1", "https://hooks.example.com/a/b?c=1")]
    [InlineData("https://hooks.example.com:443/x", "https://hooks.example.com/x")]
    [InlineData("https://hooks.example.com:8443/x", "https://hooks.example.com:8443/x")]
    [InlineData("https://bücher.example/x", "https://xn--bcher-kva.example/x")]
    [InlineData("https://a-1.b_c.example.com/", "https://a-1.b_c.example.com/")]
    public void An_https_name_on_443_or_8443_is_accepted(string given, string expected) =>
        Assert.Equal(expected, WebhookUrlRules.Parse(given)?.AbsoluteUri);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hooks.example.com/x")]
    [InlineData("/x")]
    [InlineData("http://hooks.example.com/x")]
    [InlineData("ftp://hooks.example.com/x")]
    [InlineData("https:hooks.example.com/x")]
    [InlineData("https:/hooks.example.com/x")]
    [InlineData("https://")]
    [InlineData("https://user@hooks.example.com/x")]
    [InlineData("https://user:secret@hooks.example.com/x")]
    [InlineData("https://hooks.example.com/x#part")]
    [InlineData("https://hooks.example.com/x#")]
    [InlineData("https://hooks.example.com:444/x")]
    [InlineData("https://hooks.example.com:80/x")]
    [InlineData("https://127.0.0.1/x")]
    [InlineData("https://93.184.215.14/x")]
    [InlineData("https://[::1]/x")]
    [InlineData("https://[2606:2800:21f:cb07::1]/x")]
    [InlineData("https://2130706433/x")]
    [InlineData("https://0x7f000001/x")]
    [InlineData("https://127.1/x")]
    [InlineData("https://127.0.0.1./x")]
    [InlineData("https://localhost/x")]
    [InlineData("https://intranet/x")]
    [InlineData("https://hooks.example.com./x")]
    [InlineData("https://hooks..example.com/x")]
    [InlineData("https://-hooks.example.com/x")]
    [InlineData("https://hooks.example.123/x")]
    [InlineData(" https://hooks.example.com/x")]
    [InlineData("https://hooks.example.com/x ")]
    [InlineData("https://hooks.example.com/a b")]
    [InlineData("https://hooks.example.com\\@evil.example/x")]
    [InlineData("https://hooks.example.com/x\r\nHost: evil")]
    [InlineData("https://hooks.exa%6dple.com/x")]
    public void Anything_else_is_refused(string? given) => Assert.Null(WebhookUrlRules.Parse(given));

    // Full-width look-alikes that a host name normalizes into @, /, #, ? or :.
    [Theory]
    [InlineData("https://evil.example.com\uFF20good.example.com/")]
    [InlineData("https://good.example.com\uFF0Fevil/")]
    [InlineData("https://evil.example.com\uFF03.good.example.com/")]
    [InlineData("https://evil.example.com\uFF1Fgood.example.com/")]
    [InlineData("https://evil.example.com\uFF1A8443/")]
    public void A_host_that_hides_a_delimiter_is_refused_not_thrown(string given) =>
        Assert.Null(WebhookUrlRules.Parse(given));

    [Theory]
    [InlineData("https://kubernetes.default.svc/x")]
    [InlineData("https://api.tenant.svc.cluster.local/x")]
    [InlineData("https://printer.local/x")]
    [InlineData("https://Printer.LOCAL/x")]
    [InlineData("https://metadata.google.internal/x")]
    [InlineData("https://hooks.localhost/x")]
    [InlineData("https://nas.home.arpa/x")]
    [InlineData("https://printer\u3002local/x")]
    public void A_name_of_the_cluster_or_the_local_network_is_refused(string given)
    {
        Assert.Null(WebhookUrlRules.Parse(given));
        // Lab only: such a name may be one of a test network.
        Assert.NotNull(WebhookUrlRules.Parse(given, internalNames: true));
    }

    [Theory]
    [InlineData("https://svc.example.com/x")]
    [InlineData("https://local.example.com/x")]
    [InlineData("https://internal.example.com/x")]
    [InlineData("https://hooks.example.localdomain.com/x")]
    [InlineData("https://hooks.notlocal/x")]
    public void A_public_name_that_only_looks_alike_is_accepted(string given) =>
        Assert.NotNull(WebhookUrlRules.Parse(given));

    [Fact]
    public void A_url_has_at_most_2048_characters()
    {
        const string start = "https://hooks.example.com/";
        Assert.NotNull(WebhookUrlRules.Parse(start + new string('a', 2048 - start.Length)));
        Assert.Null(WebhookUrlRules.Parse(start + new string('a', 2049 - start.Length)));
        // What is stored is checked too: an escaped character takes more room than the typed one.
        Assert.Null(WebhookUrlRules.Parse(start + new string('é', 1000)));
    }

    [Fact]
    public void The_lab_may_use_other_ports_and_nothing_else_changes()
    {
        Assert.Equal("https://receiver.lab.test:5001/", WebhookUrlRules.Parse("https://receiver.lab.test:5001", anyPort: true)?.AbsoluteUri);
        Assert.Null(WebhookUrlRules.Parse("http://receiver.lab.test:5001", anyPort: true));
        Assert.Null(WebhookUrlRules.Parse("https://127.0.0.1:5001", anyPort: true));
    }
}
