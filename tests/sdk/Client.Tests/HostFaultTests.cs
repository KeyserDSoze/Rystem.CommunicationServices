using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Faults between the client and the real service leave exactly one message (010-SC-002).</summary>
[Collection(HostCollection.Name)]
public sealed class HostFaultTests : IAsyncLifetime
{
    private ServiceLab lab = null!;

    public async Task InitializeAsync() => lab = await ServiceLab.CreateAsync();

    public async Task DisposeAsync() => await lab.DisposeAsync();

    private Task<long> Messages() => lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox");

    [Fact]
    public async Task A_response_lost_after_the_commit_is_repeated_and_answered_as_duplicate()
    {
        var fault = new Faults(Fault.LoseResponse);
        var receipt = await lab.Client(x => x.MaxAttempts = 4, handlers: fault).SendAsync(lab.Message());
        Assert.True(receipt.Duplicate);
        Assert.Equal(1, await Messages());
        Assert.Equal(receipt.MessageId, await lab.ScalarAsync<Guid>("SELECT id FROM email_outbox"));
        Assert.Equal(2, fault.Sent.Count);
        Assert.Equal(fault.Sent[0], fault.Sent[1]);
    }

    [Fact]
    public async Task A_gateway_error_a_silent_answer_and_a_broken_body_end_in_one_message()
    {
        var fault = new Faults(Fault.BadGateway, Fault.NeverAnswer, Fault.BreakBody);
        var receipt = await lab.Client(x => { x.MaxAttempts = 4; x.RequestTimeout = TimeSpan.FromSeconds(5); },
            handlers: fault).SendAsync(lab.Message());
        Assert.True(receipt.Duplicate);
        Assert.Equal((1L, 4), (await Messages(), fault.Sent.Count));
        Assert.Single(fault.Sent.Distinct());
    }

    [Fact]
    public async Task Throttling_by_the_service_is_waited_out()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var started = clock.GetUtcNow();
        // The window is full at first; the fault handler frees it once the refusal is on its way back.
        await lab.ResetLimitsAsync();
        await lab.Client().SendAsync(lab.Message());
        await lab.ExecuteAsync("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
        var fault = new Faults { After = async status => { if (status == 429) await lab.ResetLimitsAsync(); } };
        var send = lab.Client(x => { x.MaxAttempts = 4; x.TimeProvider = clock; x.RequestTimeout = TimeSpan.FromHours(1); },
            freshWindow: false, handlers: fault).SendAsync(lab.Message("throttled"));
        // The real service takes its own time, so the clock runs while it answers and while the client waits.
        for (var step = 0; !send.IsCompleted; step++)
        {
            Assert.True(step < 3000, "The send did not end.");
            await Task.Delay(2);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        var receipt = await send;
        Assert.False(receipt.Duplicate);
        Assert.Equal([429, 202], fault.Statuses);
        Assert.True(clock.GetUtcNow() - started >= TimeSpan.FromSeconds(60));
        Assert.Equal(2, await Messages());
    }

    [Fact]
    public async Task A_service_that_stays_busy_ends_with_the_key_that_recovers_the_message()
    {
        var accepted = await lab.Client().SendAsync(lab.Message("busy"));
        var busy = lab.Start(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new PublicEmailRequestBudget(1, TimeSpan.FromTicks(1)))));
        var fault = new Faults();
        var error = await Assert.ThrowsAsync<RystemApiException>(() =>
            lab.Client(x => x.MaxAttempts = 3, busy, handlers: fault).SendAsync(lab.Message("busy")));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, true, "busy"),
            (error.StatusCode, error.MayHaveBeenAccepted, error.IdempotencyKey));
        Assert.Equal([503, 503, 503], fault.Statuses);
        var again = await lab.Client().SendAsync(lab.Message(error.IdempotencyKey));
        Assert.Equal((accepted.MessageId, true), (again.MessageId, again.Duplicate));
        Assert.Equal(1, await Messages());
    }

    private enum Fault { None, LoseResponse, BadGateway, NeverAnswer, BreakBody }

    /// <summary>Applies one fault to each of the first requests, in order.</summary>
    private sealed class Faults(params Fault[] faults) : DelegatingHandler
    {
        public List<string> Sent { get; } = [];
        public List<int> Statuses { get; } = [];
        public Func<int, Task>? After { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var fault = Sent.Count < faults.Length ? faults[Sent.Count] : Fault.None;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Sent.Add(request.Headers.GetValues("Idempotency-Key").Single() + "\n" + body);
            if (fault == Fault.BadGateway) return new(HttpStatusCode.BadGateway) { RequestMessage = request };
            var response = await base.SendAsync(request, ct);
            Statuses.Add((int)response.StatusCode);
            if (After is not null) await After((int)response.StatusCode);
            switch (fault)
            {
                case Fault.LoseResponse:
                    response.Dispose();
                    throw new HttpRequestException("Synthetic connection reset.");
                case Fault.NeverAnswer:
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                case Fault.BreakBody:
                    response.Content = new StreamContent(new Broken());
                    break;
            }
            return response;
        }
    }

    private sealed class Broken : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Synthetic connection reset.");
        public override int Read(Span<byte> buffer) => throw new IOException("Synthetic connection reset.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            throw new IOException("Synthetic connection reset.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            throw new IOException("Synthetic connection reset.");
    }
}
