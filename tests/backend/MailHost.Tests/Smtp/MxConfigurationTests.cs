using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Rystem.CommunicationServices.MailHost.Inbound;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

public sealed class MxConfigurationTests
{
    private sealed class Environment_(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "MailHost";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static MxOptions Read(string environment, params (string Key, string? Value)[] values) =>
        // A later value replaces an earlier one.
        MxOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(values.GroupBy(x => x.Key)
            .Select(x => KeyValuePair.Create(x.Key, x.Last().Value))).Build(), new Environment_(environment));

    private static (string, string?)[] Enabled(params (string, string?)[] more) =>
    [
        ("MailHost:Role", "mx"), ("Mx:Enabled", "true"), ("Mx:Mode", "FeedbackOnly"),
        ("MailPlatform:MxHostName", "mx.platform.test"), .. more
    ];

    [Fact]
    public void The_listener_is_off_unless_enabled() => Assert.False(Read("Production", ("MailHost:Role", "mx")).Enabled);

    [Fact]
    public void Enabled_it_takes_the_ports_of_the_host_contract()
    {
        var options = Read("Production", Enabled());
        Assert.Equal((true, MxMode.FeedbackOnly, 2525, 8081, "mx.platform.test", true),
            (options.Enabled, options.Mode, options.Port, options.HealthPort, options.HostName, options.RequireCertificate));
        Assert.Null(options.Proxy);
        Assert.Equal((500, 10, 60, 120.0), (options.Limits.Total, options.Limits.PerSource, options.Limits.PerMinute,
            options.Drain.TotalSeconds));
        Assert.False(Read("Testing", Enabled()).RequireCertificate);
        var proxied = Read("Production", Enabled(("MailHost:ProxyProtocol:Mode", "Required"),
            ("MailHost:ProxyProtocol:TrustedPeers", "10.0.0.4, 10.1.0.0/16")));
        Assert.Equal([IPNetwork.Parse("10.0.0.4/32"), IPNetwork.Parse("10.1.0.0/16")], proxied.Proxy!.TrustedPeers);
    }

    [Fact]
    public void Full_mode_takes_large_messages_on_fewer_connections()
    {
        var options = Read("Production", Enabled(("Mx:Mode", "full")));
        Assert.Equal((MxMode.Full, 100, 75_497_472L, (string?)null), (options.Mode, options.Limits.Total,
            options.MaximumMessageBytes, options.PostmasterAddress));
        Assert.Empty(options.BlockLists);
        options = Read("Production", Enabled(("Mx:Mode", "Full"), ("Mx:MaximumMessageBytes", "26214400"),
            ("Mx:PostmasterAddress", "Postmaster@Mail.Test"), ("Mx:BlockLists:0", "bl.example.org"),
            ("Mx:MaximumConnections", "20")));
        Assert.Equal((20, 26_214_400L, "postmaster@mail.test"), (options.Limits.Total, options.MaximumMessageBytes,
            options.PostmasterAddress));
        Assert.Equal(["bl.example.org"], options.BlockLists);
    }

    [Theory]
    [InlineData("Mx:PostmasterAddress", "nobody")]
    [InlineData("Mx:BlockLists:0", "not a zone")]
    [InlineData("Mx:MaximumMessageBytes", "100")]
    public void Full_mode_settings_are_checked(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Read("Production", Enabled(("Mx:Mode", "Full"), (key, value))));

    [Theory]
    [InlineData("MailHost:Role", "delivery")]
    [InlineData("Mx:Mode", null)]
    [InlineData("Mx:Mode", "Everything")]
    [InlineData("Mx:Mode", "1")]
    [InlineData("MailPlatform:MxHostName", null)]
    [InlineData("MailPlatform:MxHostName", "localhost")]
    [InlineData("Mx:Port", "70000")]
    [InlineData("Mx:Port", "0")]
    [InlineData("Mx:ListenAddress", "somewhere")]
    [InlineData("Mx:MaximumConnections", "0")]
    [InlineData("Mx:MaximumConnectionsPerSource", "100000")]
    [InlineData("Mx:DrainSeconds", "0")]
    [InlineData("MailHost:ProxyProtocol:Mode", "Optional")]
    [InlineData("MailHost:ProxyProtocol:Mode", "Required")]
    public void A_wrong_setting_stops_the_process(string key, string? value) =>
        Assert.Throws<InvalidOperationException>(() => Read("Production", Enabled((key, value))));
}
