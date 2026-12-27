using System.Diagnostics;
using System.Diagnostics.Metrics;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

public enum EmailWorker { Dispatch,Retention,DnsRefresh,DsnIntake,Webhooks }
public enum WorkerOutcome { Idle,Worked,Completed,RecoveryRequired,Fault,Stopped }

/// <summary>Fixed-cardinality worker metrics; no request, entity, exception or payload tags.</summary>
public sealed class WorkerTelemetry : IDisposable
{
    public const string MeterName="Rystem.CommunicationServices.Workers";
    private readonly Meter meter;
    private readonly bool ownsMeter;
    private readonly Counter<long> cycles;
    private readonly Counter<long> pauses;
    private readonly Counter<long> attempts;
    private readonly Histogram<double> elapsed;

    public WorkerTelemetry():this(new Meter(MeterName),true) { }
    public WorkerTelemetry(Meter meter):this(meter,false) { }
    private WorkerTelemetry(Meter meter,bool ownsMeter)
    {
        this.meter=meter;
        this.ownsMeter=ownsMeter;
        cycles=meter.CreateCounter<long>("rystem.email.worker.cycles","{cycle}");
        elapsed=meter.CreateHistogram<double>("rystem.email.worker.duration","s");
        pauses=meter.CreateCounter<long>("rystem.sending.automatic_pauses","{pause}");
        attempts=meter.CreateCounter<long>("rystem.webhooks.attempts","{attempt}");
    }

    /// <summary>One webhook attempt, by its outcome alone: nothing about whose it was or where it went.</summary>
    public void Attempted(WebhookAttemptResult result)=>attempts.Add(1,new KeyValuePair<string,object?>("outcome",result switch
    {
        WebhookAttemptResult.Succeeded=>"succeeded",WebhookAttemptResult.Retrying=>"retrying",
        WebhookAttemptResult.Failed=>"failed",WebhookAttemptResult.Disabled=>"disabled",
        WebhookAttemptResult.Postponed=>"postponed",WebhookAttemptResult.LeaseLost=>"lease_lost",
        _=>throw new ArgumentOutOfRangeException(nameof(result))
    }));

    /// <summary>Writes the warning and the counter of each automatic pause this process is given (015-AC-16). The log
    /// names the organization by its identifier only.</summary>
    public async Task TellPausesAsync(PostgresDeliveryStore store,ILogger logger,CancellationToken ct,
        TimeSpan olderThan=default)
    {
        foreach(var (tenant,answered,failures,complaints) in await store.AnnounceSendingPausesAsync(olderThan,ct))
        {
            pauses.Add(1);
            if(complaints>0)
                logger.LogWarning("Sending of organization {Organization} was paused automatically: {Complaints} spam complaints about {Answered} answered recipients.",
                    tenant,complaints,answered);
            else
                logger.LogWarning("Sending of organization {Organization} was paused automatically: {Failures} permanent address failures among {Answered} answered recipients.",
                    tenant,failures,answered);
        }
    }

    public Cycle Start(EmailWorker worker)=>new(this,worker switch
    {
        EmailWorker.Dispatch=>"dispatch",EmailWorker.Retention=>"retention",
        EmailWorker.DnsRefresh=>"dns_refresh",EmailWorker.DsnIntake=>"dsn_intake",EmailWorker.Webhooks=>"webhooks",
        _=>throw new ArgumentOutOfRangeException(nameof(worker))
    });

    public sealed class Cycle : IDisposable
    {
        private readonly WorkerTelemetry owner;
        private readonly string worker;
        private readonly long started=Stopwatch.GetTimestamp();
        private string outcome="fault";
        private int disposed;

        internal Cycle(WorkerTelemetry owner,string worker)
        {
            this.owner=owner;
            this.worker=worker;
        }

        public void Complete(WorkerOutcome value)
        {
            outcome=value switch
            {
                WorkerOutcome.Idle=>"idle",WorkerOutcome.Worked=>"worked",
                WorkerOutcome.Completed=>"completed",WorkerOutcome.RecoveryRequired=>"recovery_required",
                WorkerOutcome.Fault=>"fault",WorkerOutcome.Stopped=>"stopped",
                _=>throw new ArgumentOutOfRangeException(nameof(value))
            };
        }

        public void Dispose()
        {
            if(Interlocked.Exchange(ref disposed,1)!=0) return;
            var kind=new KeyValuePair<string,object?>("worker",worker);
            var result=new KeyValuePair<string,object?>("outcome",outcome);
            owner.cycles.Add(1,kind,result);
            owner.elapsed.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,kind,result);
        }
    }

    public void Dispose()
    {
        if(ownsMeter) meter.Dispose();
    }
}
