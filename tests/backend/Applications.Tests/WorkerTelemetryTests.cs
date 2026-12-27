using System.Diagnostics.Metrics;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class WorkerTelemetryTests
{
    [Fact]
    public void Cycle_records_once_and_only_fixed_tags()
    {
        using var meter=new Meter(WorkerTelemetry.MeterName);
        using var listener=new MeterListener();
        var counts=new List<string>();
        var durations=new List<string>();
        static string Tags(ReadOnlySpan<KeyValuePair<string,object?>> tags)=>
            string.Join(",",tags.ToArray().Select(x=>$"{x.Key}={x.Value}"));
        listener.InstrumentPublished=(instrument,owner)=>
        {
            if(ReferenceEquals(instrument.Meter,meter)) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_,value,tags,_)=>{Assert.Equal(1,value);counts.Add(Tags(tags));});
        listener.SetMeasurementEventCallback<double>((_,value,tags,_)=>{Assert.True(value>=0);durations.Add(Tags(tags));});
        listener.Start();
        using var telemetry=new WorkerTelemetry(meter);
        using(var cycle=telemetry.Start(EmailWorker.Dispatch))
        {
            cycle.Complete(WorkerOutcome.RecoveryRequired);
            cycle.Dispose();
        }
        using(telemetry.Start(EmailWorker.Retention)) { }
        using(var cycle=telemetry.Start(EmailWorker.DnsRefresh)) cycle.Complete(WorkerOutcome.Idle);
        using(var cycle=telemetry.Start(EmailWorker.DsnIntake)) cycle.Complete(WorkerOutcome.Stopped);
        Assert.Equal(new[]{"worker=dispatch,outcome=recovery_required","worker=retention,outcome=fault",
            "worker=dns_refresh,outcome=idle","worker=dsn_intake,outcome=stopped"},counts);
        Assert.Equal(counts,durations);
    }

    [Fact]
    public void Webhook_attempts_are_counted_by_outcome_alone()
    {
        using var meter=new Meter(WorkerTelemetry.MeterName);
        using var listener=new MeterListener();
        var counts=new List<string>();
        listener.InstrumentPublished=(instrument,owner)=>
        {
            if(ReferenceEquals(instrument.Meter,meter) && instrument.Name=="rystem.webhooks.attempts") owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_,value,tags,_)=>
            counts.Add(value+" "+string.Join(",",tags.ToArray().Select(x=>$"{x.Key}={x.Value}"))));
        listener.Start();
        using var telemetry=new WorkerTelemetry(meter);
        foreach(var result in Enum.GetValues<WebhookAttemptResult>()) telemetry.Attempted(result);
        Assert.Equal(new[]{"1 outcome=succeeded","1 outcome=retrying","1 outcome=failed","1 outcome=disabled",
            "1 outcome=postponed","1 outcome=lease_lost"},counts);
    }
}
