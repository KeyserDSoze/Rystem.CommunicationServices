using System.Diagnostics;
using System.Diagnostics.Metrics;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public enum PublicEmailOperation { Submission, Status, Upload }

/// <summary>Local nonwaiting work bound and aggregate telemetry, not a distributed quota or rollback guarantee.</summary>
public sealed class PublicEmailRequestBudget : IDisposable
{
    public const int MaximumConcurrentRequests=32;
    public const string MeterName="Rystem.CommunicationServices.PublicEmail";
    public static readonly TimeSpan MaximumDuration=TimeSpan.FromSeconds(20);
    // A file takes as long as the caller needs to send it: fewer places, so it cannot starve the other routes.
    public const int MaximumConcurrentUploads=8;
    public static readonly TimeSpan MaximumUploadDuration=TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim slots;
    private readonly TimeSpan duration;
    private readonly SemaphoreSlim uploads;
    private readonly TimeSpan uploadDuration;
    private readonly Meter meter;
    private readonly bool ownsMeter;
    private readonly Counter<long> requests;
    private readonly Counter<long> refusals;
    private readonly UpDownCounter<long> active;
    private readonly Histogram<double> elapsed;

    public PublicEmailRequestBudget():this(MaximumConcurrentRequests,MaximumDuration) { }

    public PublicEmailRequestBudget(int capacity,TimeSpan duration,Meter? instrumentation=null,
        int uploadCapacity=MaximumConcurrentUploads,TimeSpan? uploadDuration=null)
    {
        if(capacity is <1 or >MaximumConcurrentRequests || duration<=TimeSpan.Zero || duration>MaximumDuration)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.uploadDuration=uploadDuration??MaximumUploadDuration;
        if(uploadCapacity is <1 or >MaximumConcurrentUploads || this.uploadDuration<=TimeSpan.Zero ||
            this.uploadDuration>MaximumUploadDuration) throw new ArgumentOutOfRangeException(nameof(uploadCapacity));
        slots=new SemaphoreSlim(capacity,capacity);
        uploads=new SemaphoreSlim(uploadCapacity,uploadCapacity);
        this.duration=duration;
        ownsMeter=instrumentation is null;
        meter=instrumentation??new Meter(MeterName);
        requests=meter.CreateCounter<long>("rystem.email.api.requests","{request}");
        refusals=meter.CreateCounter<long>("rystem.email.api.sending_refusals","{request}");
        active=meter.CreateUpDownCounter<long>("rystem.email.api.active","{request}");
        elapsed=meter.CreateHistogram<double>("rystem.email.api.duration","s");
    }

    /// <summary>A message the organization's sending limits or pause refused, by reason only (015-AC-16).</summary>
    public void Refused(SendingRefusalReason reason)=>refusals.Add(1,new KeyValuePair<string,object?>("reason",reason switch
    {
        SendingRefusalReason.Paused=>"paused",SendingRefusalReason.Limit=>"limit",
        SendingRefusalReason.TooManyRecipients=>"too_many_recipients",
        _=>throw new ArgumentOutOfRangeException(nameof(reason))
    }));

    public async Task<IResult> RunAsync(HttpContext http,CancellationToken ct,
        Func<CancellationToken,Task<IResult>> work,PublicEmailOperation operation=PublicEmailOperation.Submission)
    {
        var name=operation switch
        {
            PublicEmailOperation.Submission=>"submission",PublicEmailOperation.Status=>"status",
            PublicEmailOperation.Upload=>"upload",
            _=>throw new ArgumentOutOfRangeException(nameof(operation))
        };
        var tag=new KeyValuePair<string,object?>("operation",name);
        var started=Stopwatch.GetTimestamp();
        var outcome="fault";
        http.Response.Headers.CacheControl="no-store";
        try
        {
            if(ct.IsCancellationRequested)
            {
                outcome="client_cancelled";
                ct.ThrowIfCancellationRequested();
            }
            var lane=operation==PublicEmailOperation.Upload?uploads:slots;
            if(!lane.Wait(0))
            {
                outcome="saturated";
                return Unavailable(http);
            }
            try
            {
                active.Add(1,tag);
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(operation==PublicEmailOperation.Upload?uploadDuration:duration);
                try
                {
                    var result=await work(deadline.Token);
                    outcome=Classify(result);
                    return result;
                }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    outcome="deadline";
                    return Unavailable(http);
                }
                catch(Exception)
                {
                    if(ct.IsCancellationRequested)
                    {
                        outcome="client_cancelled";
                        throw new OperationCanceledException(ct);
                    }
                    // Do not surface exceptions or SQL/provider detail. A committed
                    // enqueue may already exist; retry with the same idempotency key.
                    outcome="fault";
                    return Unavailable(http);
                }
            }
            finally
            {
                lane.Release();
                active.Add(-1,tag);
            }
        }
        finally
        {
            var resultTag=new KeyValuePair<string,object?>("outcome",outcome);
            requests.Add(1,tag,resultTag);
            elapsed.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,tag,resultTag);
        }
    }

    private static string Classify(IResult result)=>(result as IStatusCodeHttpResult)?.StatusCode switch
    {
        200=>"ok",201=>"created",202=>"accepted",204=>"no_content",400=>"bad_request",401=>"unauthorized",
        403=>"forbidden",404=>"not_found",409=>"conflict",411=>"length_required",413=>"too_large",
        415=>"unsupported_media",422=>"unprocessable",429=>"throttled",503=>"unavailable",
        _=>"other"
    };

    private static IResult Unavailable(HttpContext http)
    {
        http.Response.Headers.RetryAfter="1";
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    public void Dispose()
    {
        slots.Dispose();
        uploads.Dispose();
        if(ownsMeter) meter.Dispose();
    }
}
