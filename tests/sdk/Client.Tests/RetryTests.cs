using System.Net;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

public sealed class RetryTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero));
    private readonly List<DateTimeOffset> times = [];

    private RystemEmailClient Client(FakeServer server, Action<RystemClientOptions>? configure = null) => server.Client(options =>
    {
        options.MaxAttempts = 4;
        options.TimeProvider = clock;
        configure?.Invoke(options);
    });

    private FakeServer Answering(params (HttpStatusCode Status, string? Json, string? RetryAfter)[] answers)
    {
        var server = new FakeServer();
        foreach (var (status, json, wait) in answers)
            server.Then((_, _) =>
            {
                times.Add(clock.GetUtcNow());
                return Task.FromResult(wait is null ? FakeServer.Reply(status, json)
                    : FakeServer.Reply(status, json, ("Retry-After", wait)));
            });
        return server;
    }

    private static readonly (HttpStatusCode, string?, string?) Accepted =
        (HttpStatusCode.Accepted, """{"messageId":"33333333-3333-4333-8333-333333333333","duplicate":true}""", null);

    /// <summary>Lets the clock run while the client waits.</summary>
    private async Task<T> Run<T>(Task<T> task)
    {
        for (var step = 0; !task.IsCompleted; step++)
        {
            Assert.True(step < 20_000, "The operation did not end.");
            await Task.Delay(1);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        return await task;
    }

    private TimeSpan[] Waits() => times.Skip(1).Zip(times, (next, before) => next - before).ToArray();

    [Theory]
    [InlineData(408, null)]
    [InlineData(429, null)]
    [InlineData(500, null)]
    [InlineData(502, "<html>bad gateway</html>")]
    [InlineData(503, null)]
    [InlineData(504, null)]
    [InlineData(409, """{"code":"upload_in_progress"}""")]
    [InlineData(503, """{"code":"content_check_unavailable"}""")]
    public async Task A_temporary_failure_is_retried_with_the_same_key_and_bytes(int status, string? json)
    {
        var server = Answering(((HttpStatusCode)status, json, null), Accepted);
        var receipt = await Run(Client(server).SendAsync(FakeServer.Message()));
        Assert.True(receipt.Duplicate);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(server.Requests[0].Body, server.Requests[1].Body);
        Assert.Equal(server.Requests[0].Headers["Idempotency-Key"], server.Requests[1].Headers["Idempotency-Key"]);
        Assert.Equal(receipt.IdempotencyKey, server.Requests[0].Headers["Idempotency-Key"]);
    }

    [Theory]
    [InlineData(400, null)]
    [InlineData(401, null)]
    [InlineData(403, null)]
    [InlineData(404, null)]
    [InlineData(409, """{"code":"idempotency_conflict"}""")]
    [InlineData(409, """{"code":"recipient_suppressed"}""")]
    [InlineData(411, null)]
    [InlineData(413, null)]
    [InlineData(415, null)]
    [InlineData(422, """{"code":"content_rejected"}""")]
    [InlineData(501, null)]
    [InlineData(301, null)]
    public async Task A_final_answer_is_not_retried(int status, string? json)
    {
        var server = Answering(((HttpStatusCode)status, json, null), Accepted);
        await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server).SendAsync(FakeServer.Message())));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Lost_connections_and_unreadable_answers_are_retried()
    {
        var server = new FakeServer().Fail(new HttpRequestException("reset")).Fail(new IOException("reset"))
            .Then(HttpStatusCode.Accepted, "{\"mess").Then(HttpStatusCode.Accepted,
                """{"messageId":"33333333-3333-4333-8333-333333333333","duplicate":true}""");
        await Run(Client(server).SendAsync(FakeServer.Message()));
        Assert.Equal(4, server.Requests.Count);
        Assert.Single(server.Requests.Select(x => x.Headers["Idempotency-Key"]).Distinct());
    }

    [Fact]
    public async Task A_request_that_takes_too_long_is_retried()
    {
        var server = new FakeServer().Then(async (_, ct) =>
        {
            times.Add(clock.GetUtcNow());
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }).Accepted();
        await Run(Client(server, x => x.RequestTimeout = TimeSpan.FromSeconds(10)).SendAsync(FakeServer.Message()));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Four_attempts_with_growing_waits_then_the_failure_says_the_key_to_reuse()
    {
        var server = Answering((HttpStatusCode.ServiceUnavailable, null, null));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server).SendAsync(FakeServer.Message())));
        Assert.Equal(4, server.Requests.Count);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, true), (error.StatusCode, error.MayHaveBeenAccepted));
        Assert.Equal(server.Requests[0].Headers["Idempotency-Key"], error.IdempotencyKey);
        var waits = Waits();
        for (var i = 0; i < 3; i++)
        {
            var planned = Math.Pow(2, i);
            Assert.InRange(waits[i].TotalSeconds, planned * 0.8, planned * 1.2 + 0.5);
        }
    }

    [Theory]
    [InlineData("30")]
    [InlineData("Mon, 28 Dec 2026 10:00:30 GMT")]
    public async Task Retry_after_is_waited_in_full(string header)
    {
        var server = Answering((HttpStatusCode.TooManyRequests, null, header), Accepted);
        await Run(Client(server).SendAsync(FakeServer.Message()));
        Assert.InRange(Waits()[0].TotalSeconds, 29.5, 31);
    }

    [Fact]
    public async Task A_wait_longer_than_accepted_is_left_to_the_caller()
    {
        var server = Answering((HttpStatusCode.TooManyRequests,
            """{"code":"sending_limit_reached","window":"hour","retryAfterSeconds":121}""", "121"), Accepted);
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server).SendAsync(FakeServer.Message())));
        Assert.Equal((TimeSpan.FromSeconds(121), false), (error.RetryAfter, error.MayHaveBeenAccepted));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task No_retry_starts_after_the_deadline_of_the_operation()
    {
        var server = Answering((HttpStatusCode.ServiceUnavailable, null, "40"));
        var start = clock.GetUtcNow();
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server, x =>
        {
            x.OperationTimeout = TimeSpan.FromSeconds(100);
            x.MaxAttempts = 10;
        }).SendAsync(FakeServer.Message())));
        Assert.Equal(3, server.Requests.Count);
        Assert.Equal(TimeSpan.FromSeconds(40), error.RetryAfter);
        Assert.True(clock.GetUtcNow() - start < TimeSpan.FromSeconds(101));
    }

    [Fact]
    public async Task The_deadline_also_ends_a_request_in_flight()
    {
        var server = new FakeServer().Then(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var start = clock.GetUtcNow();
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server, x =>
        {
            x.OperationTimeout = TimeSpan.FromSeconds(45);
            x.RequestTimeout = TimeSpan.FromSeconds(30);
        }).SendAsync(FakeServer.Message())));
        Assert.True(error.MayHaveBeenAccepted);
        Assert.Equal(2, server.Requests.Count);
        Assert.InRange((clock.GetUtcNow() - start).TotalSeconds, 44, 47);
    }

    public static TheoryData<bool, HttpStatusCode, string?> Refusals() => new()
    {
        { false, HttpStatusCode.TooManyRequests, null },
        { false, HttpStatusCode.ServiceUnavailable, "content_check_unavailable" },
        { true, HttpStatusCode.ServiceUnavailable, null },
        { true, HttpStatusCode.InternalServerError, null },
        { true, HttpStatusCode.BadGateway, null },
        { true, HttpStatusCode.RequestTimeout, null }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Whether_it_may_have_been_accepted_depends_on_what_answered(bool may, HttpStatusCode status, string? code)
    {
        var server = Answering((status, code is null ? null : $$"""{"code":"{{code}}"}""", null));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server).SendAsync(FakeServer.Message())));
        Assert.Equal(may, error.MayHaveBeenAccepted);
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    public async Task A_connection_never_made_sent_nothing(HttpRequestError reason)
    {
        var server = new FakeServer().Fail(new HttpRequestException(reason));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server).SendAsync(FakeServer.Message())));
        Assert.Equal((null, false, 4), (error.StatusCode, error.MayHaveBeenAccepted, server.Requests.Count));
    }

    [Fact]
    public async Task One_doubtful_attempt_stays_doubtful_whatever_follows()
    {
        var server = Answering((HttpStatusCode.ServiceUnavailable, null, null), (HttpStatusCode.TooManyRequests, null, null),
            (HttpStatusCode.Forbidden, """{"code":"sending_paused"}""", null));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => Run(Client(server).SendAsync(FakeServer.Message())));
        Assert.Equal((RystemErrorCode.SendingPaused, true), (error.ErrorCode, error.MayHaveBeenAccepted));
    }

    [Fact]
    public async Task Retries_keep_the_api_key_they_started_with()
    {
        var server = Answering((HttpStatusCode.ServiceUnavailable, null, null), Accepted);
        var calls = 0;
        await Run(Client(server, x => { x.ApiKey = null; x.ApiKeyProvider = _ => new("key-" + ++calls); })
            .SendAsync(FakeServer.Message()));
        Assert.Equal(["Bearer key-1", "Bearer key-1"], server.Requests.Select(x => x.Headers["Authorization"]));
    }

    [Fact]
    public async Task Cancelling_a_wait_after_a_doubtful_attempt_says_so_and_gives_the_key()
    {
        using var cancel = new CancellationTokenSource();
        var server = new FakeServer().Then((_, _) =>
        {
            cancel.CancelAfter(20);
            return Task.FromResult(FakeServer.Reply(HttpStatusCode.ServiceUnavailable, null, ("Retry-After", "60")));
        });
        var error = await Assert.ThrowsAsync<RystemOperationCanceledException>(() =>
            Client(server).SendAsync(FakeServer.Message(), cancel.Token));
        Assert.Equal((true, cancel.Token), (error.MayHaveBeenAccepted, error.CancellationToken));
        Assert.Equal(server.Requests[0].Headers["Idempotency-Key"], error.IdempotencyKey);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Cancelling_after_a_definitive_refusal_or_before_sending_says_nothing_was_accepted()
    {
        using var cancel = new CancellationTokenSource();
        var server = new FakeServer().Then((_, _) =>
        {
            cancel.CancelAfter(20);
            return Task.FromResult(FakeServer.Reply(HttpStatusCode.TooManyRequests, null, ("Retry-After", "60")));
        });
        var waiting = await Assert.ThrowsAsync<RystemOperationCanceledException>(() =>
            Client(server).SendAsync(FakeServer.Message(), cancel.Token));
        Assert.False(waiting.MayHaveBeenAccepted);
        var before = await Assert.ThrowsAsync<RystemOperationCanceledException>(() =>
            Client(server).SendAsync(FakeServer.Message(), cancel.Token));
        Assert.False(before.MayHaveBeenAccepted);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Cancelling_a_request_in_flight_leaves_it_doubtful()
    {
        using var cancel = new CancellationTokenSource();
        var server = new FakeServer().Then(async (_, ct) =>
        {
            cancel.CancelAfter(20);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var error = await Assert.ThrowsAsync<RystemOperationCanceledException>(() =>
            Client(server).SendAsync(FakeServer.Message(), cancel.Token));
        Assert.True(error.MayHaveBeenAccepted);
        var read = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Client(server).GetStatusAsync(Guid.NewGuid(), cancel.Token));
        Assert.IsNotType<RystemOperationCanceledException>(read);
    }

    [Fact]
    public async Task A_read_is_retried_too_and_an_uncertain_message_is_never_sent_again()
    {
        var id = Guid.NewGuid();
        var server = new FakeServer().Accepted(id).Then(HttpStatusCode.ServiceUnavailable).Then(HttpStatusCode.OK,
            $$"""{"messageId":"{{id}}","state":"uncertain","attemptCount":1,"createdAt":"2026-12-28T10:00:00Z","failure":"handoff_unknown"}""");
        var client = Client(server);
        await client.SendAsync(FakeServer.Message());
        var status = await Run(client.GetStatusAsync(id));
        Assert.Equal((MessageState.Uncertain, MessageFailure.HandoffUnknown), (status.State, status.Failure));
        Assert.Equal([HttpMethod.Post, HttpMethod.Get, HttpMethod.Get], server.Requests.Select(x => x.Method));
    }
}
