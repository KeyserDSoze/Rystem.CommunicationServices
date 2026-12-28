using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class PublicEmailRequestBudgetTests
{
    [Fact]
    public async Task Saturation_refuses_before_work_and_releases_after_completion()
    {
        using var budget=new PublicEmailRequestBudget(1,TimeSpan.FromSeconds(10));
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,async ct=>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return Results.Ok();
        });
        await entered.Task;
        var saturated=new DefaultHttpContext();
        var result=await budget.RunAsync(saturated,CancellationToken.None,_=>throw new InvalidOperationException());
        Assert.Equal(503,Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("1",saturated.Response.Headers.RetryAfter.ToString());
        Assert.Equal("no-store",saturated.Response.Headers.CacheControl.ToString());
        release.SetResult();
        Assert.Equal(200,Assert.IsAssignableFrom<IStatusCodeHttpResult>(await first).StatusCode);
        var after=await budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,_=>Task.FromResult(Results.Ok()));
        Assert.Equal(200,Assert.IsAssignableFrom<IStatusCodeHttpResult>(after).StatusCode);
    }

    [Fact]
    public async Task Deadline_and_client_cancellation_do_not_leak_slots()
    {
        using var budget=new PublicEmailRequestBudget(1,TimeSpan.FromMilliseconds(100));
        var context=new DefaultHttpContext();
        var timed=await budget.RunAsync(context,CancellationToken.None,async ct=>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan,ct);
            return Results.Ok();
        });
        Assert.Equal(503,Assert.IsAssignableFrom<IStatusCodeHttpResult>(timed).StatusCode);
        using var canceled=new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>budget.RunAsync(new DefaultHttpContext(),
            canceled.Token,async ct=>
            {
                await canceled.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return Results.Ok();
            }));
        var failure=await budget.RunAsync(new DefaultHttpContext(),
            CancellationToken.None,_=>throw new InvalidOperationException("private synthetic detail"));
        Assert.Equal(503,Assert.IsAssignableFrom<IStatusCodeHttpResult>(failure).StatusCode);
        var after=await budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,_=>Task.FromResult(Results.Ok()));
        Assert.Equal(200,Assert.IsAssignableFrom<IStatusCodeHttpResult>(after).StatusCode);
    }

    [Fact]
    public void Upload_places_are_shared_out_by_key_and_organization()
    {
        Assert.Equal((2,4),(PublicEmailRequestBudget.MaximumConcurrentUploadsPerKey,
            PublicEmailRequestBudget.MaximumConcurrentUploadsPerOrganization));
        using var budget=new PublicEmailRequestBudget();
        Guid organization=Guid.NewGuid(),other=Guid.NewGuid(),first=Guid.NewGuid(),second=Guid.NewGuid(),third=Guid.NewGuid();
        var place=budget.TryUpload(organization,first)!;
        Assert.NotNull(budget.TryUpload(organization,first));
        Assert.Null(budget.TryUpload(organization,first));
        Assert.NotNull(budget.TryUpload(organization,second));
        Assert.NotNull(budget.TryUpload(organization,second));
        Assert.Null(budget.TryUpload(organization,third));
        Assert.NotNull(budget.TryUpload(other,third));
        place.Dispose();
        place.Dispose();
        Assert.NotNull(budget.TryUpload(organization,third));
        Assert.Null(budget.TryUpload(organization,third));
    }

#pragma warning disable CA2022 // These reads are about when the bytes come, not how many.
    [Fact]
    public async Task Only_the_time_spent_waiting_for_the_caller_counts_and_a_burst_buys_no_silence()
    {
        var pace=new UploadPace(1000,TimeSpan.FromMilliseconds(500));
        var buffer=new byte[100_000];

        // What has arrived is not lost because the platform was slow to take it.
        using (var body=new PacedUploadBody(new Trickle(10,TimeSpan.Zero),pace))
        {
            for(var i=0;i<3;i++)
            {
                await Task.Delay(400);
                Assert.Equal(10,await body.ReadAsync(buffer,CancellationToken.None));
            }
            Assert.False(body.TooSlow);
        }

        // 100 s of bytes at once, then silence: the patience and no more.
        using (var body=new PacedUploadBody(new Trickle(100_000,TimeSpan.Zero,then:Timeout.InfiniteTimeSpan),pace))
        {
            Assert.Equal(100_000,await body.ReadAsync(buffer,CancellationToken.None));
            var started=System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<IOException>(async()=>await body.ReadAsync(buffer,CancellationToken.None));
            Assert.True(body.TooSlow);
            Assert.InRange(started.Elapsed,TimeSpan.FromMilliseconds(400),TimeSpan.FromSeconds(10));
        }

        // Half the rate: refused although bytes keep coming.
        using (var body=new PacedUploadBody(new Trickle(50,TimeSpan.FromMilliseconds(100),then:TimeSpan.FromMilliseconds(100)),pace))
        {
            await Assert.ThrowsAsync<IOException>(async()=>
            {
                for(var i=0;i<100;i++) await body.ReadAsync(buffer,CancellationToken.None);
            });
            Assert.True(body.TooSlow);
        }

        // Cancelling stays cancelling.
        using (var body=new PacedUploadBody(new Trickle(10,Timeout.InfiniteTimeSpan),pace))
        {
            using var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await body.ReadAsync(buffer,cancel.Token));
            Assert.False(body.TooSlow);
        }
    }

#pragma warning restore CA2022

    /// <summary>So many bytes after so long, and then after another while.</summary>
    private sealed class Trickle(int count,TimeSpan first,TimeSpan? then=null) : MemoryStream
    {
        private readonly TimeSpan next=then??first;
        private TimeSpan wait=first;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
        {
            await Task.Delay(wait,ct);
            wait=next;
            return count;
        }
    }

    [Fact]
    public async Task Uploads_have_their_own_places_and_longer_deadline()
    {
        Assert.Equal((8,TimeSpan.FromMinutes(5)),
            (PublicEmailRequestBudget.MaximumConcurrentUploads,PublicEmailRequestBudget.MaximumUploadDuration));
        using var budget=new PublicEmailRequestBudget(1,TimeSpan.FromMilliseconds(100),uploadCapacity:1,
            uploadDuration:TimeSpan.FromSeconds(30));
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,async ct=>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return Results.StatusCode(201);
        },PublicEmailOperation.Upload);
        await entered.Task;
        var second=await budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,
            _=>throw new InvalidOperationException(),PublicEmailOperation.Upload);
        Assert.Equal(503,Assert.IsAssignableFrom<IStatusCodeHttpResult>(second).StatusCode);
        var send=await budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,_=>Task.FromResult(Results.Ok()));
        Assert.Equal(200,Assert.IsAssignableFrom<IStatusCodeHttpResult>(send).StatusCode);
        await Task.Delay(300);
        release.SetResult();
        Assert.Equal(201,Assert.IsAssignableFrom<IStatusCodeHttpResult>(await first).StatusCode);
    }

    [Fact]
    public async Task Metrics_have_only_fixed_operation_and_outcome_tags()
    {
        using var meter=new Meter(PublicEmailRequestBudget.MeterName);
        using var listener=new MeterListener();
        var measurements=new List<(string Name,long Value,string Tags)>();
        var durations=new List<string>();
        static string Tags(ReadOnlySpan<KeyValuePair<string,object?>> tags)=>
            string.Join(",",tags.ToArray().Select(x=>$"{x.Key}={x.Value}"));
        listener.InstrumentPublished=(instrument,owner)=>
        {
            if(ReferenceEquals(instrument.Meter,meter)) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument,value,tags,_)=>measurements.Add((instrument.Name,value,Tags(tags))));
        listener.SetMeasurementEventCallback<double>((_,value,tags,_)=>{Assert.True(value>=0);durations.Add(Tags(tags));});
        listener.Start();
        using var budget=new PublicEmailRequestBudget(1,TimeSpan.FromSeconds(10),meter);
        var context=new DefaultHttpContext();
        context.Request.Path="/private-synthetic-path";
        context.Request.Headers.Authorization="Bearer synthetic-secret";
        await budget.RunAsync(context,CancellationToken.None,_=>Task.FromResult(Results.Accepted()),
            PublicEmailOperation.Submission);
        await budget.RunAsync(context,CancellationToken.None,_=>throw new InvalidOperationException("synthetic-exception"),
            PublicEmailOperation.Status);
        Assert.Equal(new[]{"operation=submission,outcome=accepted","operation=status,outcome=fault"},
            measurements.Where(x=>x.Name=="rystem.email.api.requests").Select(x=>x.Tags));
        Assert.Equal(new long[]{1,-1,1,-1},measurements.Where(x=>x.Name=="rystem.email.api.active").Select(x=>x.Value));
        Assert.Equal(new[]{"operation=submission,outcome=accepted","operation=status,outcome=fault"},durations);
        Assert.DoesNotContain(measurements,x=>x.Tags.Contains("synthetic",StringComparison.Ordinal));
    }
}
