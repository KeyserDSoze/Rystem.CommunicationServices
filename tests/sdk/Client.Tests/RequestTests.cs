using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

public sealed class RequestTests
{
    private static readonly string[] Private =
        [FakeServer.Key, "billing@secret-domain.test", "ada@private.test", "Confidential subject", "Confidential body"];

    [Fact]
    public async Task A_send_posts_the_message_with_the_key_and_an_idempotency_key()
    {
        var server = new FakeServer().Accepted();
        var message = new EmailMessage
        {
            SenderId = Guid.NewGuid(), From = "a@example.com", To = ["t@example.org"], Cc = ["c@example.org"],
            Bcc = ["b@example.org"], ReplyTo = ["r@example.com"], Subject = "Hi", TextBody = "Text",
            HtmlBody = "<p>Html</p>", Unsubscribe = EmailUnsubscribe.Custom(new Uri("https://lists.example.com/u/1"), "leave@example.com"),
            IdempotencyKey = "order-4711"
        };
        var receipt = await server.Client().SendAsync(message);
        var request = Assert.Single(server.Requests);
        Assert.Equal((HttpMethod.Post, "https://mail.example.test/api/email/messages"), (request.Method, request.Uri.AbsoluteUri));
        Assert.Equal("Bearer " + FakeServer.Key, request.Headers["Authorization"]);
        Assert.Equal("order-4711", request.Headers["Idempotency-Key"]);
        Assert.StartsWith("application/json", request.Headers["Content-Type"], StringComparison.Ordinal);
        var body = request.Json;
        Assert.Equal(["senderId", "from", "recipients", "cc", "bcc", "replyTo", "subject", "textBody", "htmlBody", "unsubscribe"],
            body.Select(x => x.Key));
        Assert.Equal(message.SenderId, body["senderId"]!.GetValue<Guid>());
        Assert.Equal("""["t@example.org"]""", body["recipients"]!.ToJsonString());
        Assert.Equal("""{"mode":"custom","url":"https://lists.example.com/u/1","mailto":"leave@example.com"}""",
            body["unsubscribe"]!.ToJsonString());
        Assert.Equal("order-4711", receipt.IdempotencyKey);
    }

    [Fact]
    public async Task What_is_not_set_is_not_sent_and_hosted_unsubscribe_has_only_its_mode()
    {
        var server = new FakeServer().Accepted();
        var message = FakeServer.Message();
        message = new()
        {
            SenderId = message.SenderId, From = message.From, To = message.To, Cc = [], Subject = "s", HtmlBody = "<p>x</p>",
            Unsubscribe = EmailUnsubscribe.Hosted
        };
        await server.Client().SendAsync(message);
        var body = server.Requests[0].Json;
        Assert.Equal(["senderId", "from", "recipients", "subject", "htmlBody", "unsubscribe"], body.Select(x => x.Key));
        Assert.Equal("""{"mode":"hosted"}""", body["unsubscribe"]!.ToJsonString());
    }

    [Fact]
    public async Task A_template_send_names_the_template_and_its_variables()
    {
        var template = Guid.NewGuid();
        var server = new FakeServer().Then(HttpStatusCode.Accepted,
            $$"""{"messageId":"{{Guid.NewGuid()}}","duplicate":false,"templateVersion":3}""");
        var receipt = await server.Client().SendAsync(new EmailMessage
        {
            SenderId = Guid.NewGuid(), From = "a@example.com", To = ["t@example.org"],
            Template = new EmailTemplate(template)
            {
                Version = 2,
                Variables = new JsonObject
                {
                    ["name"] = "Ada", ["order"] = 42, ["paid"] = true, ["note"] = null,
                    ["items"] = new JsonArray("Tea", "Cups"), ["at"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                }
            }
        });
        var body = server.Requests[0].Json;
        Assert.Equal(["senderId", "from", "recipients", "templateId", "templateVersion", "variables"], body.Select(x => x.Key));
        Assert.Equal(template, body["templateId"]!.GetValue<Guid>());
        Assert.Equal(2, body["templateVersion"]!.GetValue<int>());
        Assert.Equal("""{"name":"Ada","order":42,"paid":true,"note":null,"items":["Tea","Cups"],"at":"2026-01-02T03:04:05Z"}""",
            body["variables"]!.ToJsonString());
        Assert.Equal(3, receipt.TemplateVersion);
    }

    [Fact]
    public async Task A_message_is_either_inline_or_a_template()
    {
        var server = new FakeServer().Accepted();
        var client = server.Client();
        var template = new EmailTemplate(Guid.NewGuid());
        EmailMessage With(string? subject, string? text, string? html, EmailTemplate? chosen) => new()
        {
            SenderId = Guid.NewGuid(), From = "a@example.com", To = ["t@example.org"],
            Subject = subject, TextBody = text, HtmlBody = html, Template = chosen
        };
        foreach (var message in new[]
        {
            With("s", null, null, template), With(null, "t", null, template), With(null, null, "<p>h</p>", template),
            With(null, null, null, null), With("s", null, null, null), With(null, "t", null, null)
        })
            await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync(message));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Text_is_sent_as_utf8_and_not_as_escapes()
    {
        var server = new FakeServer().Accepted();
        var text = "Perché 漢字 😀 <b>&'\"\\ \n\t";
        await server.Client().SendAsync(new EmailMessage
        {
            SenderId = Guid.NewGuid(), From = "a@example.com", To = ["t@example.org"], Subject = "è 😀", TextBody = text,
            Template = null
        });
        var raw = Encoding.UTF8.GetString(server.Requests[0].Body);
        Assert.Contains("Perché 漢字 😀 <b>&'\\\"\\\\ \\n\\t", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", raw, StringComparison.Ordinal);
        Assert.Equal(text, server.Requests[0].Json["textBody"]!.GetValue<string>());
    }

    [Fact]
    public async Task Text_that_is_not_valid_unicode_is_refused_before_sending()
    {
        var server = new FakeServer().Accepted();
        await Assert.ThrowsAsync<ArgumentException>(() => server.Client().SendAsync(new EmailMessage
        {
            SenderId = Guid.NewGuid(), From = "a@example.com", To = ["t@example.org"], Subject = "s", TextBody = "a\ud800b"
        }));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Status_and_events_are_read_from_their_routes()
    {
        var id = Guid.NewGuid();
        var server = new FakeServer()
            .Then(HttpStatusCode.OK, $$"""{"messageId":"{{id}}","state":"pending","attemptCount":0,"createdAt":"2026-12-28T10:00:00+00:00","completedAt":null,"failure":null,"temporaryBounces":0,"hardBounces":0,"transport":null,"recipients":[]}""")
            .Then(HttpStatusCode.OK, """{"events":[],"nextAfter":null}""");
        var client = server.Client();
        await client.GetStatusAsync(id);
        await client.GetEventsAsync(id, after: 4, limit: 10);
        Assert.Equal((HttpMethod.Get, $"https://mail.example.test/api/email/messages/{id:D}"),
            (server.Requests[0].Method, server.Requests[0].Uri.AbsoluteUri));
        Assert.Equal($"https://mail.example.test/api/email/messages/{id:D}/events?after=4&limit=10", server.Requests[1].Uri.AbsoluteUri);
        Assert.False(server.Requests[0].Headers.ContainsKey("Idempotency-Key"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetEventsAsync(id, after: -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetEventsAsync(id, limit: 101));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetEventsAsync(id, limit: 0));
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData("https://mail.example.test/base/path")]
    [InlineData("https://mail.example.test/base/path/")]
    public async Task A_base_address_may_have_a_path(string address)
    {
        var server = new FakeServer().Accepted();
        await server.Client(x => x.BaseAddress = new Uri(address)).SendAsync(FakeServer.Message());
        Assert.Equal("https://mail.example.test/base/path/api/email/messages", server.Requests[0].Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://mail.example.test/")]
    [InlineData("http://localhost:8080/")]
    [InlineData("https://user:password@mail.example.test/")]
    [InlineData("https://mail.example.test/?a=1")]
    [InlineData("https://mail.example.test/#a")]
    [InlineData("/api")]
    public void Only_a_plain_https_address_is_accepted(string address)
    {
        var options = new RystemClientOptions { BaseAddress = new Uri(address, UriKind.RelativeOrAbsolute), ApiKey = FakeServer.Key };
        var error = Assert.Throws<ArgumentException>(() => new RystemEmailClient(options));
        Assert.DoesNotContain("password", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_options_must_be_complete_and_sensible()
    {
        static RystemClientOptions Options(Action<RystemClientOptions> change)
        {
            var options = new RystemClientOptions { BaseAddress = FakeServer.Address, ApiKey = FakeServer.Key };
            change(options);
            return options;
        }
        foreach (var options in new[]
        {
            Options(x => x.BaseAddress = null), Options(x => x.ApiKey = null),
            Options(x => x.ApiKeyProvider = _ => new("other")), Options(x => x.MaxAttempts = 0),
            Options(x => x.MaxAttempts = 11), Options(x => x.RequestTimeout = TimeSpan.Zero),
            Options(x => x.UploadTimeout = TimeSpan.Zero), Options(x => x.OperationTimeout = TimeSpan.Zero),
            Options(x => x.MaxRetryAfter = TimeSpan.FromSeconds(-1)), Options(x => x.UploadConcurrency = 0),
            Options(x => x.UploadConcurrency = 9)
        })
            Assert.ThrowsAny<ArgumentException>(() => new RystemEmailClient(options));
    }

    [Fact]
    public async Task An_unusable_api_key_fails_without_showing_it()
    {
        var server = new FakeServer().Accepted();
        foreach (var key in new[] { "secret\r\nX-Injected: 1", "secret key", "sécret", "" })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                server.Client(x => { x.ApiKey = null; x.ApiKeyProvider = _ => new(key); }).SendAsync(FakeServer.Message()));
            if (key.Length > 0) Assert.DoesNotContain("cret", error.ToString(), StringComparison.Ordinal);
        }
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task The_key_is_asked_once_for_each_operation_so_it_can_rotate()
    {
        var server = new FakeServer().Accepted();
        var calls = 0;
        var client = server.Client(x => { x.ApiKey = null; x.ApiKeyProvider = _ => new("key-" + ++calls); });
        await client.SendAsync(FakeServer.Message());
        await client.SendAsync(FakeServer.Message());
        Assert.Equal(["Bearer key-1", "Bearer key-2"], server.Requests.Select(x => x.Headers["Authorization"]));
    }

    [Fact]
    public async Task Each_operation_has_an_idempotency_key_of_its_own_and_a_given_one_is_checked()
    {
        var server = new FakeServer().Accepted();
        var client = server.Client();
        var first = await client.SendAsync(FakeServer.Message());
        var second = await client.SendAsync(FakeServer.Message());
        Assert.Matches("^[A-Za-z0-9._-]{32,128}$", first.IdempotencyKey);
        Assert.NotEqual(first.IdempotencyKey, second.IdempotencyKey);
        Assert.Equal(first.IdempotencyKey, server.Requests[0].Headers["Idempotency-Key"]);
        Assert.NotEqual(IdempotencyKey.New(), IdempotencyKey.New());
        foreach (var invalid in new[] { "", "with space", "é", new string('k', 129), "a/b" })
        {
            var message = new EmailMessage
            {
                SenderId = Guid.NewGuid(), From = "a@example.com", To = ["t@example.org"], Subject = "s", TextBody = "t",
                IdempotencyKey = invalid
            };
            await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync(message));
        }
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_one_that_was_followed_is_an_error()
    {
        var server = new FakeServer().Then(HttpStatusCode.TemporaryRedirect, null, ("Location", "https://elsewhere.test/"));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(FakeServer.Message()));
        Assert.Equal(HttpStatusCode.TemporaryRedirect, error.StatusCode);
        Assert.Single(server.Requests);

        var followed = new FakeServer().Then((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            RequestMessage = new(HttpMethod.Post, "https://elsewhere.test/api/email/messages"),
            Content = new StringContent($$"""{"messageId":"{{Guid.NewGuid()}}","duplicate":false}""")
        }));
        await Assert.ThrowsAsync<RystemApiException>(() => followed.Client().SendAsync(FakeServer.Message()));
    }

    [Fact]
    public async Task A_redirect_followed_by_the_handler_of_the_caller_is_recognized()
    {
        using var certificate = TestCertificate.Create();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapPost("/api/email/messages", () => Results.Redirect("/elsewhere", preserveMethod: true));
        app.MapPost("/elsewhere", () => Results.Text(
            $$"""{"messageId":"{{Guid.NewGuid()}}","duplicate":false}""", "application/json", statusCode: 202));
        await app.StartAsync();
        var port = new Uri(app.Urls.Single()).Port;
        // Follows redirects, as a handler does unless told otherwise.
        using var http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = (_, presented, _, _) => presented?.GetCertHashString() == certificate.GetCertHashString() }
        });
        var client = new RystemEmailClient(http, new RystemClientOptions
        {
            BaseAddress = new Uri($"https://localhost:{port}/"), ApiKey = FakeServer.Key, MaxAttempts = 1
        });
        var error = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(FakeServer.Message()));
        Assert.Contains("redirected", error.Message, StringComparison.Ordinal);
        Assert.True(error.MayHaveBeenAccepted);
    }

    [Fact]
    public async Task A_handler_that_only_rewrites_the_address_is_not_taken_for_a_redirect()
    {
        var server = new FakeServer().Accepted();
        using var http = new HttpClient(new Rewriting { InnerHandler = server });
        var client = new RystemEmailClient(http, new RystemClientOptions { BaseAddress = FakeServer.Address, ApiKey = FakeServer.Key });
        await client.SendAsync(FakeServer.Message());
        Assert.Equal("instance-3.internal", server.Requests.Single().Uri.Host);
    }

    private sealed class Rewriting : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Host = "instance-3.internal" }.Uri;
            return base.SendAsync(request, ct);
        }
    }

    [Fact]
    public void The_handlers_the_package_creates_follow_no_redirect()
    {
        Assert.False(RystemEmailClient.CreateHandler().AllowAutoRedirect);
        var services = new ServiceCollection();
        services.AddRystemEmailClient(x => { x.BaseAddress = FakeServer.Address; x.ApiKey = FakeServer.Key; });
        using var provider = services.BuildServiceProvider();
        HttpMessageHandler handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(RystemEmailClient.HttpClientName);
        while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler!;
        var primary = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(primary.AllowAutoRedirect);
        Assert.False(primary.UseCookies);
    }

    [Fact]
    public async Task The_client_is_registered_once_and_logs_nothing_private()
    {
        var logs = new Recorder();
        var server = new FakeServer().Accepted().Then(HttpStatusCode.Conflict, """{"code":"recipient_suppressed"}""");
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddRystemEmailClient(x => { x.BaseAddress = FakeServer.Address; x.ApiKey = FakeServer.Key; })
            .ConfigurePrimaryHttpMessageHandler(() => server);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IRystemEmailClient>();
        Assert.Same(client, provider.GetRequiredService<IRystemEmailClient>());
        await client.SendAsync(FakeServer.Message());
        await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(FakeServer.Message()));
        Assert.NotEmpty(logs.Lines);
        foreach (var secret in Private) Assert.DoesNotContain(logs.Lines, x => x.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Neither_text_of_objects_nor_of_errors_shows_anything_private()
    {
        var options = new RystemClientOptions { BaseAddress = FakeServer.Address, ApiKey = FakeServer.Key };
        var message = FakeServer.Message();
        var template = new EmailTemplate(Guid.NewGuid()) { Variables = new JsonObject { ["x"] = "Confidential body" } };
        var texts = new List<string> { options.ToString()!, message.ToString()!, template.ToString()!, EmailUnsubscribe.Hosted.ToString()! };
        foreach (var server in new[]
        {
            new FakeServer().Then(HttpStatusCode.BadRequest, """{"code":"missing_template_variable","variable":"confidential_variable"}"""),
            new FakeServer().Then(HttpStatusCode.InternalServerError, """{"code":"Confidential body"}"""),
            new FakeServer().Fail(new HttpRequestException("broken")),
            new FakeServer().Then(HttpStatusCode.Accepted, "Confidential body")
        })
        {
            var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(message));
            texts.Add(error.ToString());
        }
        foreach (var secret in Private.Append("confidential_variable"))
            Assert.DoesNotContain(texts, x => x.Contains(secret, StringComparison.Ordinal));
    }

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            Lines.Enqueue(state.ToString()!);
            return null;
        }
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}
