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
