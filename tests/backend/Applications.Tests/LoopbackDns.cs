using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Rystem.CommunicationServices.Tests;

internal sealed record LoopbackRecord(string Owner, int Type, byte[] Data)
{
    public static LoopbackRecord A(string owner, string address) => new(owner, 1, IPAddress.Parse(address).GetAddressBytes());
    public static LoopbackRecord Aaaa(string owner, string address) => new(owner, 28, IPAddress.Parse(address).GetAddressBytes());
    public static LoopbackRecord Ns(string owner, string target) => new(owner, 2, Name(target));
    public static LoopbackRecord Cname(string owner, string target) => new(owner, 5, Name(target));
    public static LoopbackRecord Ptr(string owner, string target) => new(owner, 12, Name(target));
    public static LoopbackRecord Mx(string owner, int preference, string exchange) =>
        new(owner, 15, [(byte)(preference >> 8), (byte)preference, .. Name(exchange)]);
    public static LoopbackRecord Srv(string owner, int priority, int weight, int port, string target) => new(owner, 33,
        [(byte)(priority >> 8), (byte)priority, (byte)(weight >> 8), (byte)weight, (byte)(port >> 8), (byte)port, .. Name(target)]);
    public static LoopbackRecord Txt(string owner, params string[] strings) =>
        new(owner, 16, strings.SelectMany(x => new[] { (byte)Encoding.UTF8.GetByteCount(x) }.Concat(Encoding.UTF8.GetBytes(x))).ToArray());

    public static byte[] Name(string value)
    {
        var bytes = new List<byte>();
        foreach (var label in value.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            bytes.Add((byte)label.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(label));
        }
        bytes.Add(0);
        return [.. bytes];
    }
}

internal sealed record LoopbackReply(IReadOnlyList<LoopbackRecord> Records, int Rcode = 0, bool Ad = false, bool Cd = false,
    bool Truncated = false, bool Silent = false);

/// <summary>A scripted resolver on 127.0.0.1, over UDP and TCP, recording what it was asked.</summary>
internal sealed class LoopbackDns : IDisposable
{
    private readonly UdpClient udp;
    private readonly TcpListener tcp;
    private readonly CancellationTokenSource stop = new();

    public LoopbackDns()
    {
        tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        Endpoint = (IPEndPoint)tcp.LocalEndpoint;
        udp = new UdpClient(Endpoint);
        _ = UdpAsync();
        _ = TcpAsync();
    }

    public IPEndPoint Endpoint { get; }
    /// <summary>Name, type number and whether the question came over TCP.</summary>
    public Func<string, int, bool, LoopbackReply> Answer { get; set; } = (_, _, _) => new([], 3);
    public List<(string Name, int Type)> Questions { get; } = [];

    private byte[]? Reply(byte[] q, bool overTcp)
    {
        var labels = new List<string>();
        var at = 12;
        while (q[at] != 0)
        {
            labels.Add(Encoding.ASCII.GetString(q, at + 1, q[at]));
            at += q[at] + 1;
        }
        var type = BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(at + 1));
        var end = at + 5;
        var name = string.Join('.', labels).ToLowerInvariant();
        lock (Questions) Questions.Add((name, type));
        var reply = Answer(name, type, overTcp);
        if (reply.Silent) return null;
        var records = reply.Truncated ? [] : reply.Records;
        var packet = new List<byte>
        {
            q[0], q[1], (byte)(0x81 | (reply.Truncated ? 2 : 0)),
            (byte)(0x80 | reply.Rcode | (reply.Ad ? 0x20 : 0) | (reply.Cd ? 0x10 : 0)),
            0, 1, (byte)(records.Count >> 8), (byte)records.Count, 0, 0, 0, 0
        };
        packet.AddRange(q[12..end]);
        foreach (var record in records)
        {
            packet.AddRange(LoopbackRecord.Name(record.Owner));
            packet.AddRange([(byte)(record.Type >> 8), (byte)record.Type, 0, 1, 0, 0, 1, 44,
                (byte)(record.Data.Length >> 8), (byte)record.Data.Length]);
            packet.AddRange(record.Data);
        }
        return [.. packet];
    }

    private async Task UdpAsync()
    {
        try
        {
            while (true)
            {
                var request = await udp.ReceiveAsync(stop.Token);
                if (Reply(request.Buffer, false) is { } reply)
                    await udp.SendAsync(reply, request.RemoteEndPoint, stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task TcpAsync()
    {
        try
        {
            while (true)
            {
                using var peer = await tcp.AcceptTcpClientAsync(stop.Token);
                var stream = peer.GetStream();
                var prefix = new byte[2];
                await stream.ReadExactlyAsync(prefix, stop.Token);
                var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
                await stream.ReadExactlyAsync(query, stop.Token);
                if (Reply(query, true) is not { } reply) continue;
                await stream.WriteAsync(new[] { (byte)(reply.Length >> 8), (byte)reply.Length }, stop.Token);
                await stream.WriteAsync(reply, stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException or IOException) { }
    }

    public void Dispose()
    {
        stop.Cancel();
        udp.Dispose();
        tcp.Stop();
    }
}
