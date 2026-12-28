using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>What an application puts around the client must not change what a send promises.</summary>
public sealed class PipelineTests
{
    private const string Uploads = "/api/email/uploads";
    private static readonly byte[] Pdf = "synthetic pdf bytes"u8.ToArray();

    private static void Configure(RystemClientOptions options)
    {
        options.BaseAddress = FakeServer.Address;
        options.ApiKey = FakeServer.Key;
        options.MaxAttempts = 2;
    }

    [Theory]
    [InlineData("every client, before")]
    [InlineData("every client, after")]
    [InlineData("this client")]
    [InlineData("hedging")]
    public async Task A_resilience_handler_is_not_put_around_the_client(string added)
    {
        var services = new ServiceCollection();
        // "Every client, before" is what the service defaults of .NET Aspire do, without their waits.
        static void Standard(IHttpClientBuilder x) =>
            x.AddStandardResilienceHandler(o => o.Retry.Delay = TimeSpan.FromMilliseconds(1));
        if (added == "every client, before") services.ConfigureHttpClientDefaults(Standard);
        if (added == "hedging") services.ConfigureHttpClientDefaults(x => x.AddStandardHedgingHandler());
        var calls = 0;
        var server = new FakeServer().Then((_, _) => ++calls == 1
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Synthetic reset after the message was stored."))
            : Task.FromResult(FakeServer.Reply(HttpStatusCode.TooManyRequests, null, ("Retry-After", "0"))));
        var client = services.AddRystemEmailClient(Configure).ConfigurePrimaryHttpMessageHandler(() => server);
        if (added == "this client") Standard(client);
        if (added == "every client, after") services.ConfigureHttpClientDefaults(Standard);
        await using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<RystemApiException>(() =>
            provider.GetRequiredService<IRystemEmailClient>().SendAsync(FakeServer.Message()));

        Assert.True(error.MayHaveBeenAccepted);
        // The attempts of the client, and no others.
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task A_request_another_retry_layer_sent_again_stays_in_doubt()
    {
        var calls = 0;
        var server = new Wire(_ => ++calls == 1
            ? throw new HttpRequestException("Synthetic reset after the message was stored.")
            : FakeServer.Reply(HttpStatusCode.Forbidden, """{"code":"sending_paused"}"""));
        var options = new RystemClientOptions();
        Configure(options);
        var client = new RystemEmailClient(new Resending { InnerHandler = server }, options);

        var error = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(FakeServer.Message()));

        Assert.Equal((RystemErrorCode.SendingPaused, true, 2), (error.ErrorCode, error.MayHaveBeenAccepted, calls));
    }

    [Fact]
    public async Task A_file_sent_again_by_a_retry_layer_is_read_again_from_a_new_stream()
    {
        var bodies = new List<byte[]>();
        var server = new Wire(sent =>
        {
            if (sent.Path != Uploads) return FakeServer.Reply(HttpStatusCode.Accepted,
                """{"messageId":"33333333-3333-4333-8333-333333333333","duplicate":false}""");
            bodies.Add(sent.Body);
            return bodies.Count == 1 ? FakeServer.Reply(HttpStatusCode.ServiceUnavailable) : FakeServer.Reply(HttpStatusCode.Created, """
                {"uploadId":"44444444-4444-4444-8444-444444444444","state":"ready","length":19,"sha256":"00","scan":"clean",
                 "expiresAt":"2026-12-29T10:00:00Z","duplicate":false}
                """);
        });
        var options = new RystemClientOptions();
        Configure(options);
        var client = new RystemEmailClient(new Resending { InnerHandler = server }, options);
        var message = FakeServer.Message();

        await client.SendAsync(new()
        {
            SenderId = message.SenderId, From = message.From, To = message.To, Subject = "s", TextBody = "t",
            Attachments = [EmailAttachment.FromStream("a.bin", () => new ForwardOnly(Pdf))]
        });

        Assert.Equal([Pdf, Pdf], bodies);
    }

    [Fact]
    public async Task Any_other_failure_of_the_pipeline_keeps_the_key_and_the_doubt()
    {
        foreach (var failure in new Exception[]
        {
            new TimeoutRejectedException("Synthetic."), new BrokenCircuitException("Synthetic."),
            new ObjectDisposedException("Synthetic."), new InvalidOperationException("Synthetic.")
        })
        {
            var server = new FakeServer().Fail(failure);
            var error = await Assert.ThrowsAsync<RystemApiException>(() =>
                server.Client(x => x.MaxAttempts = 4).SendAsync(FakeServer.Message()));
            Assert.Same(failure, error.InnerException);
            // The client does not know what it is, so it does not try again by itself.
            var sent = Assert.Single(server.Requests);
            Assert.Equal((null, true, sent.Headers["Idempotency-Key"]),
                (error.StatusCode, error.MayHaveBeenAccepted, error.IdempotencyKey));
            var read = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().GetStatusAsync(Guid.NewGuid()));
            Assert.False(read.MayHaveBeenAccepted);
        }
    }

    [Fact]
    public async Task A_cancellation_a_pipeline_reports_its_own_way_is_still_a_cancellation()
    {
        using var cancel = new CancellationTokenSource();
        var server = new FakeServer().Then((_, _) =>
        {
            cancel.Cancel();
            throw new TimeoutRejectedException("Synthetic.");
        });
        var error = await Assert.ThrowsAsync<RystemOperationCanceledException>(() =>
            server.Client().SendAsync(FakeServer.Message(), cancel.Token));
        Assert.True(error.MayHaveBeenAccepted);
    }

    /// <summary>A retry layer as resilience libraries have them: the same request, sent once more.</summary>
    private sealed class Resending : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                var response = await base.SendAsync(request, ct);
                if ((int)response.StatusCode < 500) return response;
            }
            catch (HttpRequestException) { }
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>Writes each body out as a connection does, so that nothing is kept for a second time.</summary>
    private sealed class Wire(Func<(string Path, byte[] Body), HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var written = new MemoryStream();
            await request.Content!.CopyToAsync(written, ct);
            var response = answer((request.RequestUri!.AbsolutePath, written.ToArray()));
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class ForwardOnly(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }
}
