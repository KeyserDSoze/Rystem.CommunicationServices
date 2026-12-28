using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.AspNetCore.Http;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A webhook reaches only a public address that was checked, over verified TLS, and nothing of the answer
/// is followed or kept (003-FR-012, FR-018, FR-019, 003-AC-07).</summary>
public sealed class SafeWebhookClientTests : IAsyncLifetime
{
    private static CancellationToken Ct => CancellationToken.None;
    private readonly FakeHostResolver resolver = new();
    private WebhookTestReceiver receiver = null!;

    public async Task InitializeAsync()
    {
        receiver = await WebhookTestReceiver.StartAsync("receiver.test");
        resolver.Records["receiver.test"] = ["127.0.0.1"];
        resolver.Records["other.test"] = ["127.0.0.1"];
        resolver.Records["private.test"] = ["127.0.0.1"];
        resolver.Records["mixed.test"] = ["93.184.215.14", "127.0.0.1"];
        resolver.Records["metadata.test"] = ["169.254.169.254"];
        resolver.Records["v6.test"] = ["::1"];
        resolver.Records["mapped.test"] = ["::ffff:127.0.0.1"];
        resolver.Records["tenant.test"] = ["10.0.0.5"];
    }

    public async Task DisposeAsync() => await receiver.DisposeAsync();

    private SafeWebhookClient Client(bool allowPrivate = true, TimeSpan? timeout = null, bool trust = true,
        IHostResolver? names = null) => new(names ?? resolver,
            new WebhookDestinationOptions(allowPrivate, AllowAnyPort: true)
            {
                Timeout = timeout ?? TimeSpan.FromSeconds(10), TrustPolicy = trust ? receiver.Trust : null
            });

    private static WebhookRequest Request(string url) =>
        new(url, "evt_1", 1798113600, "v1,c2lnbmF0dXJl", Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"data\":{}}"));

    [Fact]
    public async Task The_receiver_gets_the_signed_post_of_the_contract()
    {
        var client = Client();
        var sent = Request(receiver.Url(path: "/hook?tenant=a%20b"));

        var result = await client.SendAsync(sent, Ct);

        Assert.Equal((204, (WebhookFailure?)null), (result.StatusCode, result.Failure));
        Assert.True(result.Succeeded);
        var received = Assert.Single(receiver.Requests);
        Assert.Equal(("POST", "/hook?tenant=a%20b"), (received.Method, received.Path));
        Assert.Equal("application/json; charset=utf-8", received.Headers["content-type"]);
        Assert.Equal("Rystem-Webhooks/1", received.Headers["user-agent"]);
        Assert.Equal("evt_1", received.Headers["webhook-id"]);
        Assert.Equal("1798113600", received.Headers["webhook-timestamp"]);
        Assert.Equal("v1,c2lnbmF0dXJl", received.Headers["webhook-signature"]);
        Assert.Equal($"receiver.test:{receiver.Port}", received.Headers["host"]);
        Assert.Equal(sent.Body, received.Body);
        Assert.Contains(received.Protocol, new[] { SslProtocols.Tls12, SslProtocols.Tls13 });
        foreach (var name in new[] { "authorization", "cookie", "traceparent", "expect" })
            Assert.False(received.Headers.ContainsKey(name), name);
    }

    [Theory]
    [InlineData("private.test")]
    [InlineData("mixed.test")]
    [InlineData("metadata.test")]
    [InlineData("v6.test")]
    [InlineData("mapped.test")]
    [InlineData("tenant.test")]
    public async Task A_name_with_any_address_that_is_not_public_receives_nothing(string host)
    {
        var client = Client(allowPrivate: false);

        var result = await client.SendAsync(Request(receiver.Url(host)), Ct);

        Assert.Equal((null, (WebhookFailure?)WebhookFailure.Address), (result.StatusCode, result.Failure));
        Assert.Equal(0, receiver.Connections);
    }

    [Theory]
    [InlineData("http://receiver.test/")]
    [InlineData("https://user:password@receiver.test/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://receiver.test/#part")]
    [InlineData("not a url")]
    public async Task A_url_the_rules_refuse_is_not_even_resolved(string url)
    {
        var names = new CountingResolver("127.0.0.1");
        var client = Client(names: names);

        Assert.Equal(WebhookFailure.Url, (await client.SendAsync(Request(url), Ct)).Failure);
        Assert.Equal((0, 0), (names.Calls, receiver.Connections));
    }

    [Theory]
    [InlineData("099")]
    [InlineData("007")]
    public async Task A_status_below_100_is_a_response_failure_without_a_code(string status)
    {
        receiver.RawAnswer = $"HTTP/1.1 {status} Odd\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

        var result = await Client().SendAsync(Request(receiver.Url()), Ct);

        Assert.Equal((null, (WebhookFailure?)WebhookFailure.Response), (result.StatusCode, result.Failure));
    }

    [Theory]
    [InlineData("https://receiver.default.svc/")]
    [InlineData("https://receiver.default.svc.cluster.local/")]
    [InlineData("https://metadata.google.internal/")]
    public async Task A_name_of_the_cluster_or_the_local_network_is_not_even_resolved(string url)
    {
        var names = new CountingResolver("93.184.215.14");
        var client = new SafeWebhookClient(names, new WebhookDestinationOptions());

        Assert.Equal(WebhookFailure.Url, (await client.SendAsync(Request(url), Ct)).Failure);
        Assert.Equal(0, names.Calls);
    }

    [Theory]
    // Listed by name, listed by address, and another name that leads where a listed one does.
    [InlineData("receiver.test", "receiver.test")]
    [InlineData("receiver.test", "127.0.0.1")]
    [InlineData("other.test", "receiver.test")]
    public async Task Nothing_is_sent_to_the_installation_itself(string host, string listed)
    {
        var client = new SafeWebhookClient(resolver, new WebhookDestinationOptions(AllowPrivate: true, AllowAnyPort: true)
        {
            TrustPolicy = receiver.Trust, Refused = RefusedDestinations.Parse(listed, resolver)
        });

        Assert.Equal(WebhookFailure.Url, (await client.SendAsync(Request(receiver.Url(host)), Ct)).Failure);
        Assert.Equal(0, receiver.Connections);
    }

    [Fact]
    public async Task Without_the_lab_settings_other_ports_are_refused()
    {
        var client = new SafeWebhookClient(resolver, new WebhookDestinationOptions());

        Assert.Equal(WebhookFailure.Url, (await client.SendAsync(Request(receiver.Url()), Ct)).Failure);
        Assert.Equal(0, receiver.Connections);
    }

    [Fact]
    public async Task The_name_is_resolved_once_for_each_attempt_and_the_checked_address_is_used()
    {
        // A second answer would lead elsewhere: it is only ever used by the next attempt.
        var names = new CountingResolver("127.0.0.1", "127.0.0.2");
        var client = Client(names: names);

        Assert.True((await client.SendAsync(Request(receiver.Url()), Ct)).Succeeded);
        Assert.Equal(1, names.Calls);
        Assert.Equal(WebhookFailure.Connect, (await client.SendAsync(Request(receiver.Url()), Ct)).Failure);
        Assert.Equal(2, names.Calls);
        Assert.Single(receiver.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    public async Task A_redirect_is_a_failure_and_is_not_followed(int status)
    {
        receiver.Respond = context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.Location = receiver.Url(path: "/elsewhere");
            return Task.CompletedTask;
        };
        var client = Client();

        var result = await client.SendAsync(Request(receiver.Url()), Ct);

        Assert.Equal((status, (WebhookFailure?)WebhookFailure.Status), (result.StatusCode, result.Failure));
        Assert.Equal("/hook", Assert.Single(receiver.Requests).Path);
    }

    [Fact]
    public async Task No_proxy_cookie_or_redirect_and_no_connection_is_reused()
    {
        using var handler = SafeWebhookClient.CreateHandler(resolver, new WebhookDestinationOptions());
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(TimeSpan.Zero, handler.PooledConnectionLifetime);
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Null(handler.SslOptions.CertificateChainPolicy);

        receiver.Respond = context =>
        {
            context.Response.Headers.SetCookie = "seen=1; Secure; Path=/";
            return Task.CompletedTask;
        };
        var client = Client();
        await client.SendAsync(Request(receiver.Url()), Ct);
        await client.SendAsync(Request(receiver.Url()), Ct);
        Assert.DoesNotContain(receiver.Requests, x => x.Headers.ContainsKey("cookie"));
        Assert.Equal(2, receiver.Connections);
    }

    [Fact]
    public async Task An_answer_that_does_not_come_in_time_is_a_timeout()
    {
        receiver.Respond = async context => await Task.Delay(TimeSpan.FromSeconds(20), context.RequestAborted);
        var client = Client(timeout: TimeSpan.FromMilliseconds(500));
        var started = Stopwatch.StartNew();

        var result = await client.SendAsync(Request(receiver.Url()), Ct);

        Assert.Equal((null, (WebhookFailure?)WebhookFailure.Timeout), (result.StatusCode, result.Failure));
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(450), TimeSpan.FromSeconds(8));
        Assert.True(result.Duration >= TimeSpan.FromMilliseconds(450));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_a_huge_or_endless_answer_only_a_little_is_read(bool endless)
    {
        long written = 0;
        receiver.Respond = async context =>
        {
            var block = new byte[16 * 1024];
            var headerValue = context.Response.Headers;
            headerValue.ContentType = "application/octet-stream";
            while (!context.RequestAborted.IsCancellationRequested && (endless || written < 64 * 1024 * 1024))
            {
                await context.Response.Body.WriteAsync(block, context.RequestAborted);
                written += block.Length;
                if (endless) await Task.Delay(50, context.RequestAborted);
            }
        };
        var client = Client(timeout: TimeSpan.FromSeconds(2));
        var started = Stopwatch.StartNew();

        var result = await client.SendAsync(Request(receiver.Url()), Ct);

        // The status is what counts; the rest is dropped with the connection.
        Assert.Equal((200, (WebhookFailure?)null), (result.StatusCode, result.Failure));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8));
        Assert.True(written < 32 * 1024 * 1024);
    }

    [Fact]
    public async Task A_certificate_for_another_name_or_from_an_unknown_authority_is_refused()
    {
        var client = Client();
        Assert.Equal(WebhookFailure.Tls, (await client.SendAsync(Request(receiver.Url("other.test")), Ct)).Failure);
        var untrusting = Client(trust: false);
        Assert.Equal(WebhookFailure.Tls, (await untrusting.SendAsync(Request(receiver.Url()), Ct)).Failure);
        Assert.Empty(receiver.Requests);
    }

    [Fact]
    public async Task Failures_before_an_answer_are_named()
    {
        var client = Client();
        Assert.Equal(WebhookFailure.Dns, (await client.SendAsync(Request("https://unknown.test/"), Ct)).Failure);

        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        Assert.Equal(WebhookFailure.Connect,
            (await client.SendAsync(Request($"https://receiver.test:{port}/"), Ct)).Failure);

        receiver.Respond = context =>
        {
            context.Abort();
            return Task.CompletedTask;
        };
        var closed = await client.SendAsync(Request(receiver.Url()), Ct);
        Assert.Equal((null, (WebhookFailure?)WebhookFailure.Response), (closed.StatusCode, closed.Failure));
    }

    [Theory]
    [InlineData(429, "120", 120)]
    [InlineData(503, "7200", 7200)]
    [InlineData(500, "7200", null)]
    [InlineData(429, "soon", null)]
    public async Task A_longer_wait_is_read_from_429_and_503_only(int status, string value, int? seconds)
    {
        receiver.Respond = context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.RetryAfter = value;
            return Task.CompletedTask;
        };
        var client = Client();

        var result = await client.SendAsync(Request(receiver.Url()), Ct);

        Assert.Equal(seconds is { } expected ? TimeSpan.FromSeconds(expected) : null, result.RetryAfter);
    }

    [Fact]
    public async Task A_date_to_wait_until_becomes_a_wait()
    {
        receiver.Respond = context =>
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = DateTimeOffset.UtcNow.AddHours(1).ToString("R");
            return Task.CompletedTask;
        };
        var client = Client();

        var wait = (await client.SendAsync(Request(receiver.Url()), Ct)).RetryAfter;

        Assert.InRange(wait!.Value, TimeSpan.FromMinutes(58), TimeSpan.FromMinutes(61));
    }

    [Fact]
    public async Task A_caller_that_stops_stops_the_attempt()
    {
        receiver.Respond = async context => await Task.Delay(TimeSpan.FromSeconds(20), context.RequestAborted);
        var client = Client();
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(Request(receiver.Url()), stopping.Token));
    }

    private sealed class CountingResolver(params string[] answers) : IHostResolver
    {
        public int Calls;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse(answers[Math.Min(Calls++, answers.Length - 1)])]);
    }
}
