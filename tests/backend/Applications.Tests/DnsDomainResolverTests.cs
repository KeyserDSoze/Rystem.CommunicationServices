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
        // The resolver constructor is introduced by the implementation; reflection keeps the red test buildable.
        var constructor = typeof(DnsDomainResolver).GetConstructor([typeof(IPEndPoint)]);
        Assert.NotNull(constructor);
        var resolver = (DnsDomainResolver)constructor!.Invoke([endpoint]);
        var responseTask = ReplyAsync(server, rcode, kind, timeout.Token);
        var result = await resolver.ReadTxtAsync("_rystem-verification.example.test", timeout.Token);
        await responseTask;
        if (rcode == 2) Assert.Null(result);
        else if (expected is null) Assert.Empty(result!);
        else Assert.Equal(new[] { expected }, result);
    }

    private static async Task ReplyAsync(UdpClient server, int rcode, string kind, CancellationToken ct)
    {
        var request = await server.ReceiveAsync(ct);
        var q = request.Buffer;
        var end = 12;
        while (q[end] != 0) end += q[end] + 1;
        end += 5; // root byte, QTYPE, QCLASS
        var packet = new List<byte> { q[0], q[1], 0x81, (byte)(0x80 | rcode), 0, 1, 0,
            (byte)(kind == "alias" ? 2 : kind == "empty" ? 0 : 1), 0, 0, 0, 0 };
        packet.AddRange(q[12..end]);
        if (kind == "alias")
        {
            Record(packet, [0xc0, 0x0c], 5, Name("alias.example.test"));
            Record(packet, Name("alias.example.test"), 16, Txt("proof-", "value"));
        }
        else if (kind == "txt") Record(packet, [0xc0, 0x0c], 16, Txt("proof-", "value"));
        else if (kind == "other") Record(packet, Name("other.example.test"), 16, Txt("proof-", "value"));
        await server.SendAsync(packet.ToArray(), request.RemoteEndPoint, ct);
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
}
