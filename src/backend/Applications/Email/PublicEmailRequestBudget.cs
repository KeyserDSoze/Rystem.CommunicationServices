namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Local nonwaiting work bound, not a distributed quota or rollback guarantee.</summary>
public sealed class PublicEmailRequestBudget : IDisposable
{
    public const int MaximumConcurrentRequests=32;
    public static readonly TimeSpan MaximumDuration=TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim slots;
    private readonly TimeSpan duration;

    public PublicEmailRequestBudget():this(MaximumConcurrentRequests,MaximumDuration) { }

    public PublicEmailRequestBudget(int capacity,TimeSpan duration)
    {
        if(capacity is <1 or >MaximumConcurrentRequests || duration<=TimeSpan.Zero || duration>MaximumDuration)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        slots=new SemaphoreSlim(capacity,capacity);
        this.duration=duration;
    }

    public async Task<IResult> RunAsync(HttpContext http,CancellationToken ct,
        Func<CancellationToken,Task<IResult>> work)
    {
        http.Response.Headers.CacheControl="no-store";
        ct.ThrowIfCancellationRequested();
        if(!slots.Wait(0)) return Unavailable(http);
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(duration);
            try
            {
                return await work(deadline.Token);
            }
            catch(OperationCanceledException) when(!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                // A committed enqueue may already exist; retry with the same idempotency key.
                return Unavailable(http);
            }
        }
        finally { slots.Release(); }
    }

    private static IResult Unavailable(HttpContext http)
    {
        http.Response.Headers.RetryAfter="1";
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    public void Dispose()=>slots.Dispose();
}
