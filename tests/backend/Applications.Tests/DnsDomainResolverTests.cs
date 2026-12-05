using System.Net;
using System.Net.Sockets;
using System.Text;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsDomainResolverTests
{
    [Theory]
    [InlineData(0, "txt", "proof-value")]
    [InlineData(0, "other", null)]
    [InlineData(0, "alias", null)]
    [InlineData(0, "empty", null)]
    [InlineData(3, "empty", null)]
    [InlineData(2, "empty", null)]
    public async Task Controlled_udp_dns_returns_only_exact_owner_txt(int rcode, string kind, string? expected)
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var endpoint = (IPEndPoint)server.Client.LocalEndPoint!;
        var resolver = new DnsDomainResolver(endpoint);
        var responseTask = ReplyAsync(server, rcode, kind, timeout.Token);
        var result = await resolver.ReadTxtAsync("_rystem-verification.example.test", timeout.Token);
        await responseTask;
        if (rcode == 2) Assert.Null(result);
        else if (expected is null) Assert.Empty(result!);
        else Assert.Equal(new[] { expected }, result);
    }

    private static async Task ReplyAsync(UdpClient server, int rcode, string kind, CancellationToken ct, bool ad = false, bool cd = false)
    {
        var request = await server.ReceiveAsync(ct);
        await server.SendAsync(BuildResponse(request.Buffer, rcode, kind, ad, cd), request.RemoteEndPoint, ct);
    }

    private static byte[] BuildResponse(byte[] q, int rcode, string kind, bool ad, bool cd = false)
    {
        var end = 12;
        while (q[end] != 0) end += q[end] + 1;
        end += 5; // root byte, QTYPE, QCLASS
        var packet = new List<byte> { q[0], q[1], 0x81, (byte)(0x80 | rcode | (ad ? 0x20 : 0) | (cd ? 0x10 : 0)), 0, 1, 0,
            (byte)(kind == "alias" ? 2 : kind == "empty" ? 0 : 1), 0, 0, 0, 0 };
        packet.AddRange(q[12..end]);
        if (kind == "alias")
        {
            Record(packet, [0xc0, 0x0c], 5, Name("alias.example.test"));
            Record(packet, Name("alias.example.test"), 16, Txt("proof-", "value"));
        }
        else if (kind == "txt") Record(packet, [0xc0, 0x0c], 16, Txt("proof-", "value"));
        else if (kind == "other") Record(packet, Name("other.example.test"), 16, Txt("proof-", "value"));
        return packet.ToArray();
    }

    private static byte[] Name(string value)
    {
        var bytes = new List<byte>();
        foreach (var label in value.Split('.'))
        {
            bytes.Add((byte)label.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(label));
        }
        bytes.Add(0);
        return bytes.ToArray();
    }

    private static byte[] Txt(params string[] values)
    {
        var bytes = new List<byte>();
        foreach (var value in values)
        {
            bytes.Add((byte)value.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(value));
        }
        return bytes.ToArray();
    }

    private static void Record(List<byte> packet, byte[] name, byte type, byte[] data)
    {
        packet.AddRange(name);
        packet.AddRange([0, type, 0, 1, 0, 0, 0, 30, (byte)(data.Length >> 8), (byte)data.Length]);
        packet.AddRange(data);
    }

    [Theory]
    [InlineData(true, false, 0, true)]
    [InlineData(false, false, 0, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(true, false, 3, true)]
    [InlineData(false, false, 3, false)]
    [InlineData(true, false, 2, false)]
    public async Task Required_authenticated_data_is_enforced_for_positive_and_negative_answers(bool ad, bool cd, int rcode, bool accepted)
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var resolver = new DnsDomainResolver((IPEndPoint)server.Client.LocalEndPoint!, true);
        var reply = ReplyAsync(server, rcode, rcode == 0 ? "txt" : "empty", timeout.Token, ad, cd);
        var result = await resolver.ReadTxtAsync("_rystem-verification.example.test", timeout.Token);
        await reply;
        if (!accepted) Assert.Null(result);
        else if (rcode == 3) Assert.Empty(result!);
        else Assert.Equal(new[] { "proof-value" }, result);
    }

    [Theory]
    [InlineData(null, 53, false, false)]
    [InlineData("resolver.example", 53, false, true)]
    [InlineData("0.0.0.0", 53, false, true)]
    [InlineData("::", 53, false, true)]
    [InlineData("224.0.0.1", 53, false, true)]
    [InlineData("127.0.0.1", 0, false, true)]
    [InlineData(null, 53, true, true)]
    public void Invalid_resolver_configuration_is_rejected(string? address, int port, bool ad, bool development) =>
        Assert.Throws<InvalidOperationException>(() =>
            Rystem.CommunicationServices.Applications.Email.DnsResolverConfiguration.Create(address, port, ad, development));

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", true)]
    public void Explicit_resolver_is_accepted(string address, bool ad) =>
        Assert.IsType<DnsDomainResolver>(
            Rystem.CommunicationServices.Applications.Email.DnsResolverConfiguration.Create(address, 53, ad, false));

    [Fact]
    public async Task Truncated_udp_response_falls_back_to_tcp()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var endpoint = (IPEndPoint)tcp.LocalEndpoint;
        using var udp = new UdpClient(endpoint);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reply = ReplyTcpAsync(udp, tcp, timeout.Token);
        var result = await new DnsDomainResolver(endpoint).ReadTxtAsync("_rystem-verification.example.test", timeout.Token);
        await reply;
        Assert.Equal(new[] { "proof-value" }, result);
    }

    private static async Task ReplyTcpAsync(UdpClient udp, TcpListener tcp, CancellationToken ct)
    {
        var request = await udp.ReceiveAsync(ct);
        var truncated = BuildResponse(request.Buffer, 0, "empty", false);
        truncated[2] |= 0x02;
        await udp.SendAsync(truncated, request.RemoteEndPoint, ct);
        using var peer = await tcp.AcceptTcpClientAsync(ct);
        using var stream = peer.GetStream();
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, ct);
        var query = new byte[(prefix[0] << 8) | prefix[1]];
        await stream.ReadExactlyAsync(query, ct);
        var response = BuildResponse(query, 0, "txt", false);
        await stream.WriteAsync(new byte[] { (byte)(response.Length >> 8), (byte)response.Length }, ct);
        await stream.WriteAsync(response, ct);
    }
}
