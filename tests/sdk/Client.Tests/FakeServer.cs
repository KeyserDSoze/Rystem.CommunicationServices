using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>What one request looked like when it left the client.</summary>
internal sealed record Recorded(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, byte[] Body)
{
    public JsonObject Json => JsonNode.Parse(Body)!.AsObject();
}

/// <summary>A scripted server: each request takes the next answer, or the last one again.</summary>
internal sealed class FakeServer : HttpMessageHandler
{
    private readonly object gate = new();
    private readonly List<Func<Recorded, CancellationToken, Task<HttpResponseMessage>>> script = [];
    private int next;

    public const string Key = "rystem_v1_0123456789abcdef0123456789abcdef.00000000000000000000000000000000000000000000000000000000000000ff";
    public static readonly Uri Address = new("https://mail.example.test/");

    public List<Recorded> Requests { get; } = [];

    public FakeServer Then(Func<Recorded, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        script.Add(answer);
        return this;
    }

    public FakeServer Then(HttpStatusCode status, string? json = null, params (string Name, string Value)[] headers) =>
        Then((_, _) => Task.FromResult(Reply(status, json, headers)));

    public FakeServer Fail(Exception error) => Then((_, _) => Task.FromException<HttpResponseMessage>(error));

    public FakeServer Accepted(Guid? id = null, bool duplicate = false) => Then(HttpStatusCode.Accepted,
        $$"""{"messageId":"{{id ?? Guid.NewGuid()}}","duplicate":{{(duplicate ? "true" : "false")}}}""");

    public static HttpResponseMessage Reply(HttpStatusCode status, string? json = null, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status);
        if (json is not null) response.Content = new StringContent(json, Encoding.UTF8, "application/json");
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(x => x.Key, x => string.Join(",", x.Value), StringComparer.OrdinalIgnoreCase);
        var recorded = new Recorded(request.Method, request.RequestUri!, headers, body);
        Func<Recorded, CancellationToken, Task<HttpResponseMessage>> answer;
        lock (gate)
        {
            Requests.Add(recorded);
            if (script.Count == 0) throw new InvalidOperationException("No answer was scripted.");
            answer = script[Math.Min(next++, script.Count - 1)];
        }
        var response = await answer(recorded, cancellationToken);
        response.RequestMessage ??= request;
        return response;
    }

    public RystemEmailClient Client(Action<RystemClientOptions>? configure = null)
    {
        var options = new RystemClientOptions { BaseAddress = Address, ApiKey = Key, MaxAttempts = 1 };
        configure?.Invoke(options);
        return new RystemEmailClient(new HttpClient(this), options);
    }

    public static EmailMessage Message() => new()
    {
        SenderId = Guid.Parse("11111111-1111-4111-8111-111111111111"),
        From = "billing@secret-domain.test",
        To = ["ada@private.test"],
        Subject = "Confidential subject",
        TextBody = "Confidential body"
    };
}

/// <summary>A clock that moves only when the client has stopped working and waits for it, straight to what it waits
/// for: the measured delays are exact however busy the machine is. For scripted servers, which answer at once.</summary>
internal sealed class SteppingClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly ConcurrentDictionary<Tracked, DateTimeOffset> waiting = new();
    private int changes;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Tracked(this);
        timer.Set(dueTime);
        timer.Inner = base.CreateTimer(x =>
        {
            timer.Done();
            callback(x);
        }, state, dueTime, period);
        return timer;
    }

    public async Task<T> Run<T>(Task<T> task)
    {
        for (var step = 0; !task.IsCompleted; step++)
        {
            Assert.True(step < 1000, "The operation did not end.");
            var seen = Volatile.Read(ref changes);
            await Task.WhenAny(task, Task.Delay(100));
            var due = waiting.Values.ToArray();
            if (!task.IsCompleted && seen == Volatile.Read(ref changes) && due.Length > 0)
                Advance(due.Min() > GetUtcNow() ? due.Min() - GetUtcNow() : TimeSpan.FromMilliseconds(1));
        }
        return await task;
    }

    private sealed class Tracked(SteppingClock clock) : ITimer
    {
        public ITimer? Inner { get; set; }

        public void Set(TimeSpan dueTime)
        {
            if (dueTime == Timeout.InfiniteTimeSpan) clock.waiting.TryRemove(this, out _);
            else clock.waiting[this] = clock.GetUtcNow() + dueTime;
            Interlocked.Increment(ref clock.changes);
        }

        public void Done()
        {
            clock.waiting.TryRemove(this, out _);
            Interlocked.Increment(ref clock.changes);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Set(dueTime);
            return Inner!.Change(dueTime, period);
        }

        public void Dispose()
        {
            Done();
            Inner?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Done();
            return Inner!.DisposeAsync();
        }
    }
}
