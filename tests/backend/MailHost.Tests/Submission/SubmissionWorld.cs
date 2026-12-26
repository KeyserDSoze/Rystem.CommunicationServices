using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.MailHost.Submission;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>A user who owns sender@mail.test, their app password, and the submission role started against them with
/// the roles of deploy/database and a synthetic certificate.</summary>
public abstract class SubmissionHostFixture : MxHostFixture
{
    internal async Task<SubmissionWorld> WorldAsync() => await SubmissionWorld.CreateAsync(await SubmissionLabAsync());
}

internal sealed class SubmissionWorld : IAsyncDisposable
{
    public const string HostName = "smtp.platform.test", Address = SubmissionLab.Address;
    private readonly List<IAsyncDisposable> started = [];
    private readonly SyntheticAuthority authority = new();
    private readonly string certificates = Directory.CreateTempSubdirectory("rystem-submission-").FullName;
    private string certificate = "", key = "";

    public required SubmissionLab Lab { get; init; }
    public string AuthRole { get; private set; } = "";
    public string Password => Lab.Password;
    public X509Certificate2 Root => authority.Root;

    public static async Task<SubmissionWorld> CreateAsync(SubmissionLab lab)
    {
        var world = new SubmissionWorld { Lab = lab };
        world.AuthRole = await lab.Mail.RoleAsync("rystem_mail_auth");
        (world.certificate, world.key) = world.authority.Write(world.certificates, HostName);
        return world;
    }

    public Dictionary<string, string?> Settings(params (string Key, string? Value)[] changes)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MailHost:Role"] = "submission",
            ["Submission:Enabled"] = "true",
            ["Submission:Port"] = "0",
            ["Submission:ImplicitTlsPort"] = "0",
            ["Submission:HealthPort"] = "0",
            ["Submission:ListenAddress"] = "127.0.0.1",
            ["Submission:AuthenticationFailureDelayMilliseconds"] = "1",
            ["MailPlatform:SubmissionHostName"] = HostName,
            ["ConnectionStrings:PostgresMailAuth"] = AuthRole,
            ["ConnectionStrings:PostgresMailSubmit"] = Lab.SubmitRole,
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = Lab.Mail.Folder,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(Lab.Mail.Key),
            ["Certificates:Enabled"] = "true",
            ["Certificates:Hosts:0:HostName"] = HostName,
            ["Certificates:Hosts:0:Usages"] = "Submission",
            ["Certificates:Hosts:0:DefaultFor"] = "Submission",
            ["Certificates:Hosts:0:CertificatePath"] = certificate,
            ["Certificates:Hosts:0:KeyPath"] = key
        };
        foreach (var (name, value) in changes) settings[name] = value;
        return settings;
    }

    public WebApplicationFactory<Program> Start(params (string Key, string? Value)[] changes) => Start((ILoggerProvider?)null, changes);

    public WebApplicationFactory<Program> Start(ILoggerProvider? log, params (string Key, string? Value)[] changes)
    {
        var host = MxHostFixture.Host(Settings(changes), log: log);
        started.Add(host);
        host.CreateClient().Dispose();
        return host;
    }

    public static int PortOf(WebApplicationFactory<Program> host, bool implicitTls = false)
    {
        var listeners = host.Services.GetRequiredService<SubmissionListeners>();
        return (implicitTls ? listeners.ImplicitTls : listeners.StartTls).Endpoint!.Port;
    }

    private bool Trusted(object sender, X509Certificate? presented, X509Chain? chain, SslPolicyErrors errors)
    {
        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        custom.ChainPolicy.CustomTrustStore.Add(Root);
        custom.ChainPolicy.ExtraStore.Add(authority.Intermediate);
        return presented is X509Certificate2 leaf && leaf.MatchesHostname(HostName) && custom.Build(leaf);
    }

    /// <summary>A signed-in MailKit client, as a mail program would connect.</summary>
    public async Task<SmtpClient> ClientAsync(WebApplicationFactory<Program> host, bool implicitTls, SaslMechanism? mechanism = null)
    {
        var client = new SmtpClient { ServerCertificateValidationCallback = Trusted, CheckCertificateRevocation = false, Timeout = 30_000 };
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, PortOf(host, implicitTls));
        await client.ConnectAsync(socket, HostName, PortOf(host, implicitTls),
            implicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
        if (mechanism is null) await client.AuthenticateAsync(Address, Password);
        else await client.AuthenticateAsync(mechanism);
        return client;
    }

    /// <summary>A connection to the STARTTLS port that has read the greeting and said EHLO.</summary>
    public async Task<Wire> ConnectAsync(WebApplicationFactory<Program> host)
    {
        var wire = await RawAsync(host);
        Assert.StartsWith("220 " + HostName, await wire.ReplyAsync());
        Assert.StartsWith("250", await wire.CommandAsync("EHLO client.example"));
        return wire;
    }

    public static async Task<Wire> RawAsync(WebApplicationFactory<Program> host, bool implicitTls = false)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, PortOf(host, implicitTls));
        return new(client);
    }

    public async Task<Wire> SecuredAsync(WebApplicationFactory<Program> host)
    {
        var wire = await ConnectAsync(host);
        Assert.StartsWith("220 ", await wire.CommandAsync("STARTTLS"));
        await wire.SecureAsync(Root, HostName);
        Assert.StartsWith("250", await wire.CommandAsync("EHLO client.example"));
        return wire;
    }

    public async Task<Wire> SignedInAsync(WebApplicationFactory<Program> host)
    {
        var wire = await SecuredAsync(host);
        Assert.StartsWith("235 ", await wire.CommandAsync("AUTH PLAIN " + Plain(Address, Password)));
        return wire;
    }

    public static string Plain(string user, string password) => Base64($"\0{user}\0{password}");
    public static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>One message over a signed-in connection; the answer to its end.</summary>
    public static async Task<string> SendAsync(Wire wire, byte[] message, string from = Address,
        params string[] recipients)
    {
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{from}>"));
        foreach (var recipient in recipients.Length == 0 ? ["first@example.org"] : recipients)
            Assert.StartsWith("250 ", await wire.CommandAsync($"RCPT TO:<{recipient}>"));
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
        await wire.SendAsync(message);
        return await wire.CommandAsync(".");
    }

    public Task<long> QueuedAsync() => Lab.Mail.ScalarAsync<long>("SELECT count(*) FROM email_outbox");

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(started)) await item.DisposeAsync();
        authority.Dispose();
        Directory.Delete(certificates, true);
        await Lab.DisposeAsync();
    }
}
