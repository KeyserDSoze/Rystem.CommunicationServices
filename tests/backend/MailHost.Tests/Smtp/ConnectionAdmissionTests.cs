using System.Net;
using Xunit;
using Rystem.CommunicationServices.MailHost.Hosting;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

public sealed class ConnectionAdmissionTests
{
    private static readonly byte[] Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    private static byte[] Proxy(IPAddress source, byte command = 0x21)
    {
        var address = source.GetAddressBytes();
        var length = address.Length * 2 + 4;
        var header = new List<byte>(Signature) { command, (byte)(address.Length == 4 ? 0x11 : 0x21), 0, (byte)length };
        header.AddRange(address);
        header.AddRange(address);
        header.AddRange([0xC0, 0x00, 0x00, 0x19]);
        return header.ToArray();
    }

    private static ProxyProtocolSettings Trusting(string network = "127.0.0.0/8") => new([IPNetwork.Parse(network)]);

    [Fact]
    public async Task A_source_holds_a_bounded_number_of_connections()
    {
        await using var server = await SmtpServer.StartAsync(limits: new(100, 2, 100));
        await using var first = await server.GreetedAsync();
        var second = await server.GreetedAsync();
        await using var third = await server.ConnectAsync();
        Assert.StartsWith("421 4.7.0 ", await third.ReplyAsync());
        await third.ClosedAsync();
        await second.CommandAsync("QUIT");
        await second.DisposeAsync();
        await AdmittedAsync(server);
    }

    // The server notices a closed connection shortly after the client did.
    private static async Task AdmittedAsync(SmtpServer server)
    {
        for (var i = 0; ; i++)
        {
            await using var wire = await server.ConnectAsync();
            var greeting = await wire.ReplyAsync();
            if (greeting.StartsWith("220 ", StringComparison.Ordinal)) return;
            Assert.True(i < 100, greeting);
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task A_source_opens_a_bounded_number_of_connections_a_minute()
    {
        await using var server = await SmtpServer.StartAsync(limits: new(100, 100, 3));
        for (var i = 0; i < 3; i++)
        {
            await using var wire = await server.ConnectAsync();
            Assert.StartsWith("220 ", await wire.ReplyAsync());
        }
        await using var fourth = await server.ConnectAsync();
        Assert.StartsWith("421 4.7.0 ", await fourth.ReplyAsync());
    }

    [Fact]
    public async Task The_node_holds_a_bounded_number_of_connections()
    {
        await using var server = await SmtpServer.StartAsync(limits: new(1, 100, 100));
        await using var first = await server.GreetedAsync();
        await using var second = await server.ConnectAsync();
        Assert.StartsWith("421 4.7.0 ", await second.ReplyAsync());
        await second.ClosedAsync();
    }

    [Theory]
    [InlineData("203.0.113.9")]
    [InlineData("2001:db8::9")]
    public async Task A_trusted_proxy_names_the_client(string address)
    {
        await using var server = await SmtpServer.StartAsync(proxy: Trusting());
        await using var wire = await server.ConnectAsync();
        await wire.SendAsync(Proxy(IPAddress.Parse(address)));
        Assert.StartsWith("220 ", await wire.ReplyAsync());
        await wire.CommandAsync("EHLO client.example");
        await wire.CommandAsync("MAIL FROM:<>");
        Assert.Equal(IPAddress.Parse(address), Assert.Single(server.Handler.Envelopes).ClientAddress);
    }

    [Fact]
    public async Task A_proxy_health_check_is_the_proxy_itself()
    {
        await using var server = await SmtpServer.StartAsync(proxy: Trusting());
        await using var wire = await server.ConnectAsync();
        await wire.SendAsync([.. Signature, 0x20, 0x00, 0, 0]);
        Assert.StartsWith("220 ", await wire.ReplyAsync());
    }

    [Fact]
    public async Task The_limits_of_a_source_apply_to_the_client_behind_the_proxy()
    {
        await using var server = await SmtpServer.StartAsync(proxy: Trusting(), limits: new(100, 1, 100));
        await using var first = await server.ConnectAsync();
        await first.SendAsync(Proxy(IPAddress.Parse("203.0.113.9")));
        Assert.StartsWith("220 ", await first.ReplyAsync());
        await using var same = await server.ConnectAsync();
        await same.SendAsync(Proxy(IPAddress.Parse("203.0.113.9")));
        Assert.StartsWith("421 4.7.0 ", await same.ReplyAsync());
        await using var other = await server.ConnectAsync();
        await other.SendAsync(Proxy(IPAddress.Parse("203.0.113.10")));
        Assert.StartsWith("220 ", await other.ReplyAsync());
    }

    [Fact]
    public async Task A_missing_malformed_or_oversized_header_is_dropped_silently()
    {
        await using var server = await SmtpServer.StartAsync(proxy: Trusting());
        byte[] wrong = Proxy(IPAddress.Parse("203.0.113.9"));
        wrong[3] = 0;
        byte[] unknown = Proxy(IPAddress.Parse("203.0.113.9"), 0x31);
        byte[] oversized = [.. Signature, 0x21, 0x11, 0xFF, 0xFF];
        byte[] truncated = [.. Signature, 0x21, 0x11, 0, 4, 1, 2, 3, 4];
        foreach (var header in new[] { "EHLO client.example\r\n"u8.ToArray(), wrong, unknown, oversized, truncated })
        {
            await using var wire = await server.ConnectAsync();
            await wire.SendAsync(header);
            await wire.ClosedAsync();
        }
        Assert.Empty(server.Handler.Envelopes);
    }

    [Fact]
    public async Task A_header_from_an_untrusted_peer_is_not_honoured()
    {
        await using var server = await SmtpServer.StartAsync(proxy: Trusting("10.0.0.0/8"));
        await using var wire = await server.ConnectAsync();
        await wire.ClosedAsync();
    }
}
