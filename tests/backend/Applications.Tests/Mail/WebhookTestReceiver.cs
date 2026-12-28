using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed record ReceivedWebhook(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body,
    SslProtocols Protocol);

/// <summary>A customer's receiver on loopback over HTTPS, with a certificate from an authority of its own.</summary>
public sealed class WebhookTestReceiver : IAsyncDisposable
{
    private readonly SyntheticAuthority authority;
    private readonly WebApplication app;
    private readonly List<ReceivedWebhook> requests = [];
    private int connections;

    private WebhookTestReceiver(SyntheticAuthority authority, WebApplication app) => (this.authority, this.app) = (authority, app);

    public int Port { get; private set; }
    /// <summary>TCP connections accepted, whether or not a request followed.</summary>
    public int Connections => Volatile.Read(ref connections);
    public IReadOnlyList<ReceivedWebhook> Requests { get { lock (requests) return requests.ToArray(); } }
    /// <summary>What the receiver answers; 204 without one.</summary>
    public Func<HttpContext, Task>? Respond { get; set; }
    /// <summary>Bytes to answer inside TLS instead, for what a web server does not let itself say.</summary>
    public string? RawAnswer { get; set; }

    /// <summary>The trust a client needs for this receiver only. The name is still checked.</summary>
    public X509ChainPolicy Trust
    {
        get
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck
            };
            policy.CustomTrustStore.Add(authority.Root);
            return policy;
        }
    }

    public string Url(string host = "receiver.test", string path = "/hook") => $"https://{host}:{Port}{path}";

    public static async Task<WebhookTestReceiver> StartAsync(params string[] names)
    {
        var authority = new SyntheticAuthority();
        var (chain, key) = authority.Issue(names.Length == 0 ? ["receiver.test"] : names);
        using var pem = X509Certificate2.CreateFromPem(chain, key);
        var leaf = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromSeconds(1));
        builder.WebHost.UseKestrelHttpsConfiguration();
        WebhookTestReceiver? receiver = null;
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Use(next => connection =>
            {
                Interlocked.Increment(ref receiver!.connections);
                return next(connection);
            });
            listen.UseHttps(https =>
            {
                https.ServerCertificate = leaf;
                https.ServerCertificateChain = [authority.Intermediate];
            });
            listen.Use(next => async connection =>
            {
                if (receiver!.RawAnswer is not { } answer)
                {
                    await next(connection);
                    return;
                }
                var read = await connection.Transport.Input.ReadAsync();
                connection.Transport.Input.AdvanceTo(read.Buffer.End);
                await connection.Transport.Output.WriteAsync(System.Text.Encoding.ASCII.GetBytes(answer));
            });
        }));
        var app = builder.Build();
        receiver = new(authority, app);
        app.Run(receiver.HandleAsync);
        await app.StartAsync();
        receiver.Port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single()).Port;
        return receiver;
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body);
        var protocol = context.Features.Get<Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature>()?.Protocol
            ?? SslProtocols.None;
        lock (requests)
            requests.Add(new(context.Request.Method, context.Request.Path + context.Request.QueryString,
                context.Request.Headers.ToDictionary(x => x.Key.ToLowerInvariant(), x => x.Value.ToString()), body.ToArray(), protocol));
        if (Respond is { } respond) await respond(context);
        else context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public async ValueTask DisposeAsync()
    {
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
            await app.StopAsync(deadline.Token);
        await app.DisposeAsync();
        authority.Dispose();
    }
}
