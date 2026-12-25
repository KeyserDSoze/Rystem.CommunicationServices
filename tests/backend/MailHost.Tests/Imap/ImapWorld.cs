using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>One organization with a user, their mailbox and app password, and the imap role started against it with
/// the roles of deploy/database and a synthetic certificate.</summary>
public abstract class ImapHostFixture : MxHostFixture
{
    internal async Task<ImapWorld> WorldAsync(int malwareScan = 0) => await ImapWorld.CreateAsync(await MailLabAsync(), malwareScan);
}

internal sealed class ImapWorld : IAsyncDisposable
{
    public const string HostName = "imap.platform.test", Address = "anna@mail.test";
    private readonly List<IAsyncDisposable> started = [];
    private readonly SyntheticAuthority authority = new();
    private readonly string certificates = Directory.CreateTempSubdirectory("rystem-imap-").FullName;
    private string certificate = "", key = "";

    public required MailLab Lab { get; init; }
    public Guid Tenant { get; private set; }
    public Guid Domain { get; private set; }
    public Guid Anna { get; private set; }
    public Guid Mailbox { get; private set; }
    public Guid Credential { get; private set; }
    public string Password { get; private set; } = "";
    public string AuthRole { get; private set; } = "";
    public string AccessRole { get; private set; } = "";
    public X509Certificate2 Root => authority.Root;
    public MailAccessContext Context => new(Tenant, Anna, Mailbox);

    public static async Task<ImapWorld> CreateAsync(MailLab lab, int malwareScan)
    {
        var world = new ImapWorld { Lab = lab };
        world.Tenant = await lab.TenantAsync();
        world.Domain = await lab.DomainAsync(world.Tenant, "mail.test");
        world.Anna = await lab.PrincipalAsync(world.Tenant);
        world.Mailbox = await lab.MailboxAsync(world.Tenant, world.Domain, Address, world.Anna);
        (world.Credential, world.Password) = await lab.AppPasswordAsync(world.Tenant, world.Anna);
        await lab.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,malware_scan) VALUES ('{world.Tenant}',{malwareScan})");
        world.AuthRole = await lab.RoleAsync("rystem_mail_auth");
        world.AccessRole = await lab.RoleAsync("rystem_mail_access");
        (world.certificate, world.key) = world.authority.Write(world.certificates, HostName);
        return world;
    }

    public Dictionary<string, string?> Settings(params (string Key, string? Value)[] changes)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MailHost:Role"] = "imap",
            ["Imap:Enabled"] = "true",
            ["Imap:Port"] = "0",
            ["Imap:HealthPort"] = "0",
            ["Imap:ListenAddress"] = "127.0.0.1",
            ["Imap:AuthenticationFailureDelayMilliseconds"] = "1",
            ["MailPlatform:ImapHostName"] = HostName,
            ["ConnectionStrings:PostgresMailAuth"] = AuthRole,
            ["ConnectionStrings:PostgresMailAccess"] = AccessRole,
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = Lab.Folder,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(Lab.Key),
            ["Certificates:Enabled"] = "true",
            ["Certificates:Hosts:0:HostName"] = HostName,
            ["Certificates:Hosts:0:Usages"] = "Imap",
            ["Certificates:Hosts:0:DefaultFor"] = "Imap",
            ["Certificates:Hosts:0:CertificatePath"] = certificate,
            ["Certificates:Hosts:0:KeyPath"] = key
        };
        foreach (var (name, value) in changes) settings[name] = value;
        return settings;
    }

    public WebApplicationFactory<Program> Start(params (string Key, string? Value)[] changes) => Start(null, changes);

    public WebApplicationFactory<Program> Start(ILoggerProvider? log, params (string Key, string? Value)[] changes)
    {
        var host = MxHostFixture.Host(Settings(changes), log: log);
        started.Add(host);
        host.CreateClient().Dispose();
        return host;
    }

    /// <summary>The role on a clock the test moves.</summary>
    public WebApplicationFactory<Program> Start(TimeProvider clock, ILoggerProvider log, params (string Key, string? Value)[] changes)
    {
        var first = MxHostFixture.Host(Settings(changes), log: log);
        started.Add(first);
        var host = first.WithWebHostBuilder(x => x.ConfigureServices(s => s.AddSingleton(clock)));
        started.Add(host);
        host.CreateClient().Dispose();
        return host;
    }

    public static int PortOf(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<TcpListenerService>().Endpoint!.Port;

    private bool Trusted(object sender, X509Certificate? presented, X509Chain? chain, SslPolicyErrors errors)
    {
        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        custom.ChainPolicy.CustomTrustStore.Add(Root);
        custom.ChainPolicy.ExtraStore.Add(authority.Intermediate);
        return presented is X509Certificate2 leaf && leaf.MatchesHostname(HostName) && custom.Build(leaf);
    }

    /// <summary>A MailKit client over implicit TLS, not yet signed in.</summary>
    public async Task<ImapClient> ConnectClientAsync(WebApplicationFactory<Program> host)
    {
        var client = new ImapClient { ServerCertificateValidationCallback = Trusted, CheckCertificateRevocation = false, Timeout = 30_000 };
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, PortOf(host));
        await client.ConnectAsync(socket, HostName, PortOf(host), SecureSocketOptions.SslOnConnect);
        return client;
    }

    public async Task<ImapClient> ClientAsync(WebApplicationFactory<Program> host, string? user = null, string? password = null)
    {
        var client = await ConnectClientAsync(host);
        await client.AuthenticateAsync(user ?? Address, password ?? Password);
        return client;
    }

    /// <summary>A TLS connection that has read the greeting.</summary>
    public async Task<ImapWire> WireAsync(WebApplicationFactory<Program> host)
    {
        var wire = await ImapWire.ConnectAsync(PortOf(host), HostName, Root);
        wire.Greeting = await wire.ResponseAsync() ?? "";
        return wire;
    }

    public async Task<ImapWire> SignedInAsync(WebApplicationFactory<Program> host)
    {
        var wire = await WireAsync(host);
        Assert.StartsWith("s OK ", (await wire.CommandAsync("s", $"LOGIN {Address} {Password}"))[^1]);
        return wire;
    }

    /// <summary>The mailbox store as another process would use it: the way mail arrives on another node.</summary>
    public async Task<PostgresMailboxStore> StoreAsync()
    {
        var store = new PostgresMailboxStore(AccessRole, Lab.Content, new Clean());
        await store.ValidateAsync(CancellationToken.None);
        started.Add(store);
        return store;
    }

    public async Task<Guid> FolderAsync(string name, MailAccessContext? context = null)
    {
        var store = await StoreAsync();
        return (await store.ListFoldersAsync(context ?? Context, CancellationToken.None)).Single(x => x.Name == name).Id;
    }

    public async Task<AppendedMessage> DeliverAsync(string subject = "Hello", string body = "Plain body.",
        string folder = "INBOX", MessageFlags flags = MessageFlags.None, MailAccessContext? context = null, byte[]? raw = null)
    {
        var store = await StoreAsync();
        var id = await FolderAsync(folder, context);
        return await store.AppendAsync(context ?? Context, id, new(raw is null ? MailLab.Message(subject, body) : new MemoryStream(raw),
            flags, [], new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero)), CancellationToken.None);
    }

    /// <summary>A shared mailbox with an address and a grant for Anna.</summary>
    public async Task<(Guid Mailbox, MailAccessContext Context)> SharedAsync(int rights, string address = "info@mail.test")
    {
        var shared = await Lab.MailboxAsync(Tenant, Domain, address);
        await Lab.GrantAsync(Tenant, shared, Anna, rights);
        var owner = await Lab.PrincipalAsync(Tenant, "clerk-" + Guid.NewGuid().ToString("N")[..8]);
        await Lab.GrantAsync(Tenant, shared, owner, 3);
        return (shared, new(Tenant, owner, shared));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(started)) await item.DisposeAsync();
        authority.Dispose();
        Directory.Delete(certificates, true);
        await Lab.DisposeAsync();
    }

    private sealed class Clean : IContentScanner
    {
        public Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(ContentScanOutcome.Clean);
        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }
}

/// <summary>A client that sends exactly the bytes a test gives it and reads whole responses, literals included.</summary>
internal sealed partial class ImapWire(TcpClient client, SslStream stream) : IAsyncDisposable
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly byte[] buffer = new byte[8192];
    private int start, end, tags;

    public string Greeting { get; set; } = "";
    public SslStream Tls => stream;

    [GeneratedRegex(@"\{(\d+)\}$")]
    private static partial Regex Literal();

    public static async Task<ImapWire> ConnectAsync(int port, string host, X509Certificate2 root)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var tls = new SslStream(client.GetStream(), false);
        using var deadline = new CancellationTokenSource(Patience);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck,
                CustomTrustStore = { root }
            }
        }, deadline.Token);
        return new(client, tls);
    }

    public async Task SendAsync(byte[] bytes)
    {
        using var deadline = new CancellationTokenSource(Patience);
        await stream.WriteAsync(bytes, deadline.Token);
        await stream.FlushAsync(deadline.Token);
    }

    public Task SendAsync(string text) => SendAsync(Encoding.UTF8.GetBytes(text));

    private async Task<int> ByteAsync(CancellationToken ct)
    {
        if (start == end)
        {
            try { (start, end) = (0, await stream.ReadAsync(buffer, ct)); }
            catch (IOException) { end = 0; }
            if (end == 0) return -1;
        }
        return buffer[start++];
    }

    /// <summary>One response with its literals, or null when the server closed. Octets are read as Latin-1.</summary>
    public async Task<string?> ResponseAsync(CancellationToken? patience = null)
    {
        using var deadline = new CancellationTokenSource(Patience);
        var ct = patience ?? deadline.Token;
        var response = new StringBuilder();
        var line = new StringBuilder();
        while (true)
        {
            var value = await ByteAsync(ct);
            if (value < 0) return null;
            if (value != '\n')
            {
                line.Append((char)value);
                continue;
            }
            var text = line.ToString().TrimEnd('\r');
            response.Append(text);
            var literal = Literal().Match(text);
            if (!literal.Success) return response.ToString();
            response.Append("\r\n");
            for (var left = int.Parse(literal.Groups[1].Value); left > 0; left--)
            {
                var octet = await ByteAsync(ct);
                if (octet < 0) return null;
                response.Append((char)octet);
            }
            line.Clear();
        }
    }

    /// <summary>Responses up to the tagged one; a "+" or a closed connection also ends them.</summary>
    public async Task<List<string>> UntilAsync(string tag)
    {
        var responses = new List<string>();
        while (await ResponseAsync() is { } response)
        {
            responses.Add(response);
            if (response.StartsWith(tag + " ", StringComparison.Ordinal) || response.StartsWith('+')) break;
        }
        if (responses.Count == 0) responses.Add("");
        return responses;
    }

    public async Task<List<string>> CommandAsync(string tag, string command)
    {
        await SendAsync($"{tag} {command}\r\n");
        return await UntilAsync(tag);
    }

    /// <summary>Sends a command under a new tag and returns all responses as lines of one text.</summary>
    public async Task<string> RunAsync(string command) => string.Join('\n', await CommandAsync("t" + ++tags, command));

    public async Task ClosedAsync() => Assert.Null(await ResponseAsync());

    public ValueTask DisposeAsync()
    {
        stream.Dispose();
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
