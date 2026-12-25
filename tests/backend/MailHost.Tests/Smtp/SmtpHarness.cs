using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Smtp;
using Rystem.CommunicationServices.Tests;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>Accepts what the test says and records what the engine handed over.</summary>
internal sealed class FakeMailHandler : IInboundMailHandler
{
    public ConcurrentQueue<InboundEnvelope> Envelopes { get; } = new();
    public ConcurrentQueue<string> Recipients { get; } = new();
    public ConcurrentQueue<byte[]> Messages { get; } = new();
    public Func<string, SmtpReply> Recipient { get; set; } = address => address.StartsWith("unknown", StringComparison.Ordinal)
        ? new(550, "5.1.1", "No such recipient") : new(250, "2.1.5", "Ok");
    public Func<byte[], Task<SmtpReply>> Data { get; set; } = _ => Task.FromResult(new SmtpReply(250, "2.0.0", "Ok"));

    public string Text => Encoding.Latin1.GetString(Assert.Single(Messages));

    public Task<InboundStart> BeginAsync(InboundEnvelope envelope, CancellationToken ct)
    {
        Envelopes.Enqueue(envelope);
        return Task.FromResult(new InboundStart(new(250, "2.1.0", "Ok"), new Transaction(this)));
    }

    private sealed class Transaction(FakeMailHandler handler) : IInboundTransaction
    {
        public Task<SmtpReply> AddRecipientAsync(string address, CancellationToken ct)
        {
            handler.Recipients.Enqueue(address);
            return Task.FromResult(handler.Recipient(address));
        }

        public async Task<SmtpReply> AcceptAsync(Stream message, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await message.CopyToAsync(copy, ct);
            handler.Messages.Enqueue(copy.ToArray());
            return await handler.Data(copy.ToArray());
        }
    }
}

/// <summary>Every log line the server writes, for tests that look for what must not be there.</summary>
internal sealed class CapturedLog : ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
}

/// <summary>A listener on loopback with the real session engine.</summary>
internal sealed class SmtpServer : IAsyncDisposable
{
    public const string Name = "mx.platform.test";
    public static readonly SmtpProfile Profile = new(Name, CertificateUsage.Mx, 100_000, 1)
    {
        CommandTimeout = TimeSpan.FromSeconds(30), DataTimeout = TimeSpan.FromSeconds(30),
        UnknownRecipientDelay = TimeSpan.FromMilliseconds(20)
    };

    private readonly SyntheticAuthority? authority;
    private readonly string? folder;
    private readonly TcpListenerService listener;
    public FakeMailHandler Handler { get; }
    public int Port => listener.Endpoint!.Port;
    public TcpListenerService Listener => listener;
    public X509Certificate2 Root => authority!.Root;

    private SmtpServer(TcpListenerService listener, FakeMailHandler handler, SyntheticAuthority? authority, string? folder)
    {
        this.listener = listener;
        Handler = handler;
        this.authority = authority;
        this.folder = folder;
    }

    public static async Task<SmtpServer> StartAsync(SmtpProfile? profile = null, bool tls = false,
        ConnectionLimits? limits = null, ProxyProtocolSettings? proxy = null, FakeMailHandler? handler = null,
        ILogger? logger = null, TimeSpan? drain = null, IInboundMailHandler? real = null,
        ISmtpAuthentication? authentication = null)
    {
        handler ??= new FakeMailHandler();
        SyntheticAuthority? authority = null;
        string? folder = null;
        ICertificateSource certificates = new FileCertificateSource([], TimeProvider.System);
        if (tls)
        {
            authority = new SyntheticAuthority();
            folder = Directory.CreateTempSubdirectory("rystem-smtp-").FullName;
            var (certificate, key) = authority.Write(folder, Name);
            certificates = new FileCertificateSource(
                [new(Name, [CertificateUsage.Mx], [CertificateUsage.Mx], certificate, key)], TimeProvider.System);
        }
        var log = logger ?? NullLogger.Instance;
        var session = new SmtpSession(profile ?? Profile, real ?? handler, certificates, TimeProvider.System, log,
            authentication);
        var listener = new TcpListenerService(new(IPAddress.Loopback, 0)
        {
            Limits = limits ?? new(100, 100, 1000), Proxy = proxy, Drain = drain ?? TimeSpan.FromSeconds(10),
            Busy = new SmtpReply(421, "4.7.0", "Too busy").ToBytes()
        }, session.RunAsync, TimeProvider.System, log);
        await listener.StartAsync(CancellationToken.None);
        return new(listener, handler, authority, folder);
    }

    public async Task<Wire> ConnectAsync()
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        return new(client);
    }

    /// <summary>A connection that has read the greeting and said EHLO.</summary>
    public async Task<Wire> GreetedAsync()
    {
        var wire = await ConnectAsync();
        Assert.StartsWith("220 ", await wire.ReplyAsync());
        Assert.StartsWith("250", await wire.CommandAsync("EHLO client.example"));
        return wire;
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await listener.StopAsync(deadline.Token);
        authority?.Dispose();
        if (folder is not null) Directory.Delete(folder, true);
    }
}

/// <summary>A client that sends exactly the bytes a test gives it.</summary>
internal sealed class Wire(TcpClient client) : IAsyncDisposable
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly byte[] one = new byte[1];
    private Stream stream = client.GetStream();

    public SslStream? Tls => stream as SslStream;

    public Task SendAsync(string text) => SendAsync(Encoding.Latin1.GetBytes(text));

    public async Task SendAsync(byte[] bytes)
    {
        using var deadline = new CancellationTokenSource(Patience);
        await stream.WriteAsync(bytes, deadline.Token);
        await stream.FlushAsync(deadline.Token);
    }

    private async Task<string?> LineAsync()
    {
        using var deadline = new CancellationTokenSource(Patience);
        var line = new StringBuilder();
        try
        {
            while (await stream.ReadAsync(one, deadline.Token) == 1)
            {
                if (one[0] == '\n') return line.ToString().TrimEnd('\r');
                line.Append((char)one[0]);
            }
        }
        catch (IOException) { }
        return null;
    }

    /// <summary>One whole reply, its lines joined by a line feed; "" when the server closed.</summary>
    public async Task<string> ReplyAsync()
    {
        var reply = new List<string>();
        while (await LineAsync() is { } line)
        {
            reply.Add(line);
            if (line.Length < 4 || line[3] == ' ') break;
        }
        return string.Join('\n', reply);
    }

    public async Task<string> CommandAsync(string command)
    {
        await SendAsync(command + "\r\n");
        return await ReplyAsync();
    }

    /// <summary>Nothing more is said: the connection ends.</summary>
    public async Task ClosedAsync() => Assert.Equal("", await ReplyAsync());

    public async Task<SslStream> SecureAsync(X509Certificate2 root, string? sni = SmtpServer.Name)
    {
        var tls = new SslStream(stream, false);
        using var deadline = new CancellationTokenSource(Patience);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = sni ?? "",
            CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck,
                CustomTrustStore = { root }
            },
            RemoteCertificateValidationCallback = (_, _, _, errors) =>
                sni is null ? (errors & ~SslPolicyErrors.RemoteCertificateNameMismatch) == 0 : errors == SslPolicyErrors.None
        }, deadline.Token);
        stream = tls;
        return tls;
    }

    public ValueTask DisposeAsync()
    {
        stream.Dispose();
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
