using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Where the peer closes the connection instead of answering.</summary>
public enum PeerDrop { None, Greeting, Ehlo, StartTls, Auth, Mail, Rcpt, Data, DuringData, FinalReply, AfterFinalReply }

/// <summary>A scripted SMTP relay on loopback with a certificate from an authority of its own, trusted only
/// by the transport it is handed to. Replies can be replaced per command and the connection cut at any phase.</summary>
public sealed class FakeSmtpPeer : IAsyncDisposable
{
    private static readonly Lazy<(X509Certificate2 Root, X509Certificate2 Leaf)> Authority = new(CreateAuthority);
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task accepting;
    private readonly List<string> commands = [];
    private readonly List<byte[]> messages = [];

    private readonly List<IPEndPoint> clients = [];

    /// <param name="listen">Another loopback address lets two hosts share a port.</param>
    public FakeSmtpPeer(bool implicitTls = false, IPAddress? listen = null, int port = 0)
    {
        ImplicitTls = implicitTls;
        listener = new TcpListener(listen ?? IPAddress.Loopback, port);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = AcceptAsync();
    }

    public int Port { get; }
    public bool ImplicitTls { get; }
    public bool OfferStartTls { get; set; } = true;
    public bool OfferDsn { get; set; }
    public bool OfferEightBit { get; set; }
    public bool OfferPipelining { get; set; }
    public PeerDrop Drop { get; set; }
    /// <summary>Where the peer stops answering without closing.</summary>
    public PeerDrop Stall { get; set; }
    public long? Size { get; set; }
    public TimeSpan FinalReplyDelay { get; set; }
    /// <summary>A message too large to keep in the test: it is written to this file and not listed.</summary>
    public string? SaveTo { get; set; }
    /// <summary>Who connected, one for each connection.</summary>
    public IReadOnlyList<IPEndPoint> Clients { get { lock (clients) return clients.ToArray(); } }
    /// <summary>Replies by verb (GREETING, EHLO, AUTH, MAIL, RCPT, DATA, END) or "RCPT:address".</summary>
    public Dictionary<string, string> Replies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Connections { get; private set; }

    public SmtpAdditionalTrust Trust => new(Authority.Value.Root);
    public IReadOnlyList<string> Commands { get { lock (commands) return commands.ToArray(); } }
    public IReadOnlyList<byte[]> Messages { get { lock (messages) return messages.ToArray(); } }

    private async Task AcceptAsync()
    {
        var sessions = new List<Task>();
        try
        {
            while (true)
            {
                var peer = await listener.AcceptTcpClientAsync(stopping.Token);
                Connections++;
                lock (clients) clients.Add((IPEndPoint)peer.Client.RemoteEndPoint!);
                sessions.Add(ServeAsync(peer));
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        await Task.WhenAll(sessions);
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            Stream stream = client.GetStream();
            if (ImplicitTls) stream = await SecureAsync(stream);
            if (Drop == PeerDrop.Greeting) return;
            await HoldAsync(PeerDrop.Greeting);
            var greeting = Replies.GetValueOrDefault("GREETING", "220 localhost ESMTP");
            await WriteAsync(stream, greeting);
            var secured = ImplicitTls;
            var accepted = 0;
            while (await ReadLineAsync(stream) is { } line)
            {
                lock (commands) commands.Add(line);
                var verb = line.Split(' ', 2)[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO":
                    case "HELO":
                        if (Drop == PeerDrop.Ehlo) return;
                        await HoldAsync(PeerDrop.Ehlo);
                        var extensions = new List<string> { "localhost" };
                        if (!secured && OfferStartTls) extensions.Add("STARTTLS");
                        if (secured) extensions.Add("AUTH PLAIN");
                        if (secured && OfferDsn) extensions.Add("DSN");
                        if (OfferPipelining) extensions.Add("PIPELINING");
                        if (OfferEightBit) extensions.Add("8BITMIME");
                        if (Size is { } size) extensions.Add("SIZE " + size);
                        extensions.Add("ENHANCEDSTATUSCODES");
                        await WriteAsync(stream, Replies.GetValueOrDefault("EHLO", string.Join("\r\n",
                            extensions.Select((x, i) => (i == extensions.Count - 1 ? "250 " : "250-") + x))));
                        break;
                    case "STARTTLS":
                        if (Drop == PeerDrop.StartTls) return;
                        var start = Replies.GetValueOrDefault("STARTTLS", "220 2.0.0 Ready");
                        await WriteAsync(stream, start);
                        if (!start.StartsWith('2')) break;
                        stream = await SecureAsync(stream);
                        secured = true;
                        break;
                    case "AUTH":
                        if (Drop == PeerDrop.Auth) return;
                        await WriteAsync(stream, Replies.GetValueOrDefault("AUTH", "235 2.7.0 Accepted"));
                        break;
                    case "MAIL":
                        if (Drop == PeerDrop.Mail) return;
                        await HoldAsync(PeerDrop.Mail);
                        accepted = 0;
                        await WriteAsync(stream, Replies.GetValueOrDefault("MAIL", "250 2.1.0 Ok"));
                        break;
                    case "RCPT":
                        if (Drop == PeerDrop.Rcpt) return;
                        await HoldAsync(PeerDrop.Rcpt);
                        var address = line[(line.IndexOf('<') + 1)..line.IndexOf('>')];
                        var reply = Replies.GetValueOrDefault("RCPT:" + address,
                            Replies.GetValueOrDefault("RCPT", "250 2.1.5 Ok"));
                        if (reply.StartsWith('2')) accepted++;
                        await WriteAsync(stream, reply);
                        break;
                    case "DATA":
                        if (Drop == PeerDrop.Data) return;
                        await HoldAsync(PeerDrop.Data);
                        var ready = Replies.GetValueOrDefault("DATA", accepted > 0 ? "354 Go ahead" : "554 5.5.1 No valid recipients");
                        await WriteAsync(stream, ready);
                        if (!ready.StartsWith('3')) break;
                        if (Drop == PeerDrop.DuringData) { await ReadLineAsync(stream); return; }
                        if (SaveTo is { } path)
                        {
                            await SaveAsync(stream, path);
                            if (Drop == PeerDrop.FinalReply) return;
                            await HoldAsync(PeerDrop.FinalReply);
                            await WriteAsync(stream, Replies.GetValueOrDefault("END", "250 2.0.0 Ok: queued"));
                            break;
                        }
                        var data = new MemoryStream();
                        while (await ReadLineAsync(stream) is { } body && body != ".")
                            data.Write(Encoding.Latin1.GetBytes((body.StartsWith("..", StringComparison.Ordinal) ? body[1..] : body) + "\r\n"));
                        lock (messages) messages.Add(data.ToArray());
                        if (Drop == PeerDrop.FinalReply) return;
                        await HoldAsync(PeerDrop.FinalReply);
                        await Task.Delay(FinalReplyDelay, stopping.Token);
                        await WriteAsync(stream, Replies.GetValueOrDefault("END", "250 2.0.0 Ok: queued"));
                        if (Drop == PeerDrop.AfterFinalReply) return;
                        break;
                    case "QUIT":
                        await WriteAsync(stream, "221 2.0.0 Bye");
                        return;
                    case "RSET":
                    case "NOOP":
                        await WriteAsync(stream, "250 2.0.0 Ok");
                        break;
                    default:
                        await WriteAsync(stream, "502 5.5.2 Unknown");
                        break;
                }
            }
        }
        // A client that refuses the certificate or gives up closes the connection.
        catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException or OperationCanceledException) { }
    }

    // The message in the file as it was before dot stuffing. Without pipelining nothing follows its end.
    private async Task SaveAsync(Stream stream, string path)
    {
        await using var file = File.Create(path);
        var buffer = new byte[64 * 1024];
        var output = new byte[64 * 1024];
        bool lineStart = true, dotted = false, ending = false;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, stopping.Token);
            if (read == 0) throw new IOException("The message did not end.");
            var length = 0;
            foreach (var value in buffer.AsSpan(0, read))
            {
                if (ending && value == '\n')
                {
                    await file.WriteAsync(output.AsMemory(0, length), stopping.Token);
                    return;
                }
                if (ending) throw new IOException("A dot on its own line was not followed by its end.");
                if (lineStart && !dotted && value == '.')
                {
                    dotted = true;
                    continue;
                }
                if (dotted && lineStart && value == '\r')
                {
                    ending = true;
                    continue;
                }
                output[length++] = value;
                lineStart = value == '\n';
                dotted = false;
            }
            await file.WriteAsync(output.AsMemory(0, length), stopping.Token);
        }
    }

    private Task HoldAsync(PeerDrop phase) =>
        Stall == phase ? Task.Delay(Timeout.Infinite, stopping.Token) : Task.CompletedTask;

    private async Task<SslStream> SecureAsync(Stream stream)
    {
        var tls = new SslStream(stream, false);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = Authority.Value.Leaf,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, stopping.Token);
        return tls;
    }

    // Byte by byte: nothing sent before a TLS upgrade may be kept in a buffer.
    private async Task<string?> ReadLineAsync(Stream stream)
    {
        var line = new List<byte>(128);
        var one = new byte[1];
        while (await stream.ReadAsync(one, stopping.Token) == 1)
        {
            if (one[0] == '\n') return Encoding.Latin1.GetString(line.ToArray()).TrimEnd('\r');
            line.Add(one[0]);
        }
        return null;
    }

    private async Task WriteAsync(Stream stream, string reply)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\r\n"), stopping.Token);
        await stream.FlushAsync(stopping.Token);
    }

    private static (X509Certificate2, X509Certificate2) CreateAuthority()
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=Rystem synthetic SMTP authority", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var root = rootRequest.CreateSelfSigned(now.AddHours(-1), now.AddDays(1));
        var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        leafRequest.CertificateExtensions.Add(names.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var signed = leafRequest.Create(root, now.AddHours(-1), now.AddHours(23), RandomNumberGenerator.GetBytes(12));
        var leaf = X509CertificateLoader.LoadPkcs12(signed.CopyWithPrivateKey(leafKey).Export(X509ContentType.Pkcs12), null);
        return (X509CertificateLoader.LoadCertificate(root.RawData), leaf);
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        listener.Stop();
        await accepting;
        stopping.Dispose();
    }
}
