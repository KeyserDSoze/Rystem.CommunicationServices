using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>A redirect of a send would hand the message and its key to whoever it names: over real connections, the
/// handlers an application gives the client are not allowed to follow one.</summary>
public sealed class RedirectTests : IAsyncLifetime
{
    private readonly X509Certificate2 certificate = TestCertificate.Create();
    private readonly ConcurrentQueue<string> elsewhere = new();
    private WebApplication server = null!;
    private Uri address = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(x => x.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        builder.Logging.ClearProviders();
        server = builder.Build();
        server.MapPost("/api/email/messages", () => Results.Redirect("/elsewhere", preserveMethod: true));
        server.MapPost("/elsewhere", async (HttpRequest request) =>
        {
            elsewhere.Enqueue(await new StreamReader(request.Body).ReadToEndAsync());
            return Results.Ok();
        });
        await server.StartAsync();
        address = new($"https://localhost:{new Uri(server.Urls.Single()).Port}/");
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        certificate.Dispose();
    }

    private bool Trusted(X509Certificate? presented) => presented?.GetCertHashString() == certificate.GetCertHashString();

    // Both follow redirects, as handlers do unless told otherwise.
    private HttpClientHandler Following() => new()
    {
        ServerCertificateCustomValidationCallback = (_, presented, _, _) => Trusted(presented)
    };

    private SocketsHttpHandler FollowingSockets() => new()
    {
        SslOptions = { RemoteCertificateValidationCallback = (_, presented, _, _) => Trusted(presented) }
    };

    private void Configure(RystemClientOptions options)
    {
        options.BaseAddress = address;
        options.ApiKey = FakeServer.Key;
        options.MaxAttempts = 1;
    }

    private RystemClientOptions Options()
    {
        var options = new RystemClientOptions();
        Configure(options);
        return options;
    }

    private async Task Refused(IRystemEmailClient client)
    {
        var error = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(FakeServer.Message()));
        Assert.Equal(HttpStatusCode.TemporaryRedirect, error.StatusCode);
        Assert.Empty(elsewhere);
    }

    [Fact]
    public async Task A_handler_replaced_in_dependency_injection_follows_no_redirect()
    {
        var handler = Following();
        var services = new ServiceCollection();
        services.AddRystemEmailClient(Configure)
            .ConfigurePrimaryHttpMessageHandler(() => new Wrapping { InnerHandler = handler });
        await using var provider = services.BuildServiceProvider();

        await Refused(provider.GetRequiredService<IRystemEmailClient>());
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task A_handler_given_to_the_client_follows_no_redirect_and_stays_the_callers()
    {
        var handler = FollowingSockets();
        using (var client = new RystemEmailClient(new Wrapping { InnerHandler = handler }, Options()))
            await Refused(client);
        Assert.False(handler.AllowAutoRedirect);
        // Not disposed with the client.
        using var after = new HttpClient(handler, disposeHandler: false);
        using var answer = await after.PostAsync(new Uri(address, "elsewhere"), null);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
    }

    [Fact]
    public async Task A_handler_that_follows_redirects_and_is_already_in_use_is_refused()
    {
        using var handler = Following();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var used = await http.PostAsync(new Uri(address, "elsewhere"), null);
        var error = Assert.Throws<ArgumentException>(() => new RystemEmailClient(handler, Options()));
        Assert.Contains("AllowAutoRedirect", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_redirect_followed_by_a_handler_the_client_cannot_change_is_recognized()
    {
        using var client = new RystemEmailClient(new Hiding(FollowingSockets()), Options());
        var error = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(FakeServer.Message()));
        Assert.Contains("redirected", error.Message, StringComparison.Ordinal);
        Assert.True(error.MayHaveBeenAccepted);
    }

    private sealed class Wrapping : DelegatingHandler;

    /// <summary>Passes requests to a handler of its own that nothing outside can see.</summary>
    private sealed class Hiding(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker invoker = new(inner);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            invoker.SendAsync(request, ct);

        protected override void Dispose(bool disposing)
        {
            if (disposing) invoker.Dispose();
            base.Dispose(disposing);
        }
    }
}
