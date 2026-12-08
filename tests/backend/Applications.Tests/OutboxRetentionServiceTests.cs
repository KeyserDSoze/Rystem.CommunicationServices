using Rystem.CommunicationServices.Business.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class OutboxRetentionServiceTests
{
    [Fact]
    public async Task Cycle_stops_on_empty_batch_and_aggregates_partial_batches()
    {
        var store=new Stub([new(5,2),new(1,0),new(0,0),new(99,1)]);
        var result=await new OutboxRetentionService(store).RunCycleAsync(CancellationToken.None);
        Assert.Equal(new OutboxRetentionResult(6,2),result);
        Assert.Equal(3,store.Calls);
    }

    [Fact]
    public async Task Cycle_has_fixed_batch_budget_even_with_continuous_backlog()
    {
        var store=new Stub(Enumerable.Repeat(new OutboxRetentionResult(90,10),11));
        var result=await new OutboxRetentionService(store).RunCycleAsync(CancellationToken.None);
        Assert.Equal(new OutboxRetentionResult(900,100),result);
        Assert.Equal(10,store.Calls);
    }

    [Theory]
    [InlineData(-1,0)]
    [InlineData(0,-1)]
    [InlineData(101,0)]
    [InlineData(50,51)]
    public async Task Invalid_batch_fails_closed(int purged,int deleted)
    {
        var store=new Stub([new(purged,deleted)]);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new OutboxRetentionService(store).RunCycleAsync(CancellationToken.None));
        Assert.Equal(1,store.Calls);
    }

    [Fact]
    public async Task Cancellation_before_cycle_does_not_call_store()
    {
        var store=new Stub([]);
        using var cancellation=new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>new OutboxRetentionService(store).RunCycleAsync(cancellation.Token));
        Assert.Equal(0,store.Calls);
    }

    [Fact]
    public async Task Cancellation_reaches_in_flight_batch_and_prevents_next_batch()
    {
        using var cancellation=new CancellationTokenSource();
        var store=new Blocking(cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>new OutboxRetentionService(store).RunCycleAsync(cancellation.Token));
        Assert.Equal(1,store.Calls);
    }

    private sealed class Stub(IEnumerable<OutboxRetentionResult> results) : IOutboxRetentionStore
    {
        private readonly Queue<OutboxRetentionResult> queue=new(results);
        public int Calls {get;private set;}
        public Task<OutboxRetentionResult> RunBatchAsync(CancellationToken ct)
        {
            Assert.True(ct.CanBeCanceled);
            Calls++;
            return Task.FromResult(queue.Dequeue());
        }
    }

    private sealed class Blocking(CancellationTokenSource cancellation) : IOutboxRetentionStore
    {
        public int Calls {get;private set;}
        public Task<OutboxRetentionResult> RunBatchAsync(CancellationToken ct)
        {
            Calls++;
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new OutboxRetentionResult(0,0));
        }
    }
}
