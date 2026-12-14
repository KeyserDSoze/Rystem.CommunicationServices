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
        await Assert.ThrowsAsync<InvalidOperationException>(()=>budget.RunAsync(new DefaultHttpContext(),
            CancellationToken.None,_=>throw new InvalidOperationException()));
        var after=await budget.RunAsync(new DefaultHttpContext(),CancellationToken.None,_=>Task.FromResult(Results.Ok()));
        Assert.Equal(200,Assert.IsAssignableFrom<IStatusCodeHttpResult>(after).StatusCode);
    }
}
