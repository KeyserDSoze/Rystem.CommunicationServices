using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Scanning;

/// <summary>clamd over TCP or a Unix socket with zINSTREAM (001). Only "stream: OK" is clean and only "FOUND" is
/// infected; limits, errors and silence are unavailable. clamd needs StreamMaxLength and MaxFileSize of at least
/// 80M and AlertExceedsMax yes, or oversized content can be reported clean.</summary>
public sealed class ClamdContentScanner(EndPoint endpoint, TimeSpan timeout) : IContentScanner
{
    private const int ChunkBytes = 64 * 1024, MaximumReplyBytes = 4096;

    public async Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct)
    {
        var reply = await TalkAsync("zINSTREAM", content, ct);
        if (reply == "stream: OK") return ContentScanOutcome.Clean;
        return reply is not null && reply.StartsWith("stream: ", StringComparison.Ordinal) && reply.EndsWith(" FOUND", StringComparison.Ordinal)
            ? ContentScanOutcome.Infected : ContentScanOutcome.Unavailable;
    }

    public async Task<bool> PingAsync(CancellationToken ct) => await TalkAsync("zPING", null, ct) == "PONG";

    private async Task<string?> TalkAsync(string command, Stream? content, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var socket = endpoint is UnixDomainSocketEndPoint
                ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endpoint, deadline.Token);
            await using var stream = new NetworkStream(socket);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\0"), deadline.Token);
            if (content is not null)
            {
                var buffer = new byte[4 + ChunkBytes];
                int read;
                while ((read = await content.ReadAsync(buffer.AsMemory(4), deadline.Token)) > 0)
                {
                    BinaryPrimitives.WriteInt32BigEndian(buffer, read);
                    await stream.WriteAsync(buffer.AsMemory(0, 4 + read), deadline.Token);
                }
                await stream.WriteAsync(new byte[4], deadline.Token);
            }
            var reply = new byte[MaximumReplyBytes];
            var length = 0;
            while (length < reply.Length)
            {
                var read = await stream.ReadAsync(reply.AsMemory(length), deadline.Token);
                if (read == 0) break;
                length += read;
                var end = reply.AsSpan(0, length).IndexOf((byte)0);
                if (end >= 0) return Encoding.ASCII.GetString(reply, 0, end);
            }
            return null;
        }
        catch (Exception ex) when (ex is SocketException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}

public static class ContentScannerConfiguration
{
    public static IContentScanner Create(IConfiguration configuration)
    {
        var host = configuration["ContentScanner:Clamd:Host"];
        var path = configuration["ContentScanner:Clamd:SocketPath"];
        if (string.IsNullOrEmpty(host) && string.IsNullOrEmpty(path)) return new NotConfigured();
        var seconds = Number(configuration, "ContentScanner:Clamd:TimeoutSeconds", 60, 600);
        if (!string.IsNullOrEmpty(path)) return new ClamdContentScanner(new UnixDomainSocketEndPoint(path), TimeSpan.FromSeconds(seconds));
        return new ClamdContentScanner(new DnsEndPoint(host!, Number(configuration, "ContentScanner:Clamd:Port", 3310, 65535)),
            TimeSpan.FromSeconds(seconds));
    }

    private static int Number(IConfiguration configuration, string key, int fallback, int maximum)
    {
        var text = configuration[key];
        if (string.IsNullOrEmpty(text)) return fallback;
        return int.TryParse(text, out var value) && value >= 1 && value <= maximum
            ? value : throw new InvalidOperationException($"{key} is between 1 and {maximum}.");
    }

    /// <summary>Content that must be scanned is refused as temporary when there is no scanner.</summary>
    private sealed class NotConfigured : IContentScanner
    {
        public Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(ContentScanOutcome.Unavailable);
        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(false);
    }
}
