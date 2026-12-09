using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DsnCollectorPipelineTests
{
    private const string Collector="postfix-lab";
    private const string Recipient="recipient@example.net";
    private const string ReturnPath="feedback@lab.test";
    private const string QueueId="4XkQ2p1sGxz3dT9";
    private static readonly CancellationToken Ct=CancellationToken.None;
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now=new(2026,12,8,10,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>now;
        public void Advance(int seconds)=>now=now.AddSeconds(seconds);
    }

    [Fact]
    public async Task Verified_report_survives_restart_and_retries_real_authenticated_intake_until_ack()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-pipeline-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            File.SetUnixFileMode(spool,mode);
            File.SetUnixFileMode(socket,mode);
            var clock=new Clock();
            var token=Guid.NewGuid();
            var key=RandomNumberGenerator.GetBytes(32);
            using var serverVerifier=new HmacRelayAttestationVerifier(Collector,key,clock);
            var store=new Stub(token);
            var parser=new DeliveryStatusReportParser();
            var intake=new AuthenticatedDsnIntake(serverVerifier,new CorrelatedDsnIntake(
                new DsnMimeExtractor(),parser,store,new TrustedDsnApplication(parser,new RecipientBounceService(store))));
            var wire=RelayAttestationTests.Wire(token);
            var evidence=new RelayOutcomeEvidence(token,[new(Recipient,DsnAction.Failed,"5.1.1")]);
            using var channel=DsnLocalChannel.Bind(socket);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            byte[] initial;
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageVerifiedAsync(evidence,wire,Ct));
                Assert.Equal(0,store.Lookups);
                Assert.Empty(store.Writes);
                initial=await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(spool,"*.pending")),Ct);
                var listening=channel.AcceptOneAsync(intake.ApplyAsync,deadline.Token);
                Assert.Equal(DsnSpoolCycleResult.Deferred,await pipeline.RunOneAsync(deadline.Token));
                await listening;
                Assert.Equal(1,store.Lookups);
                Assert.Empty(store.Writes);
            }
            clock.Advance(50);
            store.Available=true;
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock))
            {
                Assert.Equal(initial,await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(spool,"*.pending")),Ct));
                var listening=channel.AcceptOneAsync(intake.ApplyAsync,deadline.Token);
                Assert.Equal(DsnSpoolCycleResult.Applied,await pipeline.RunOneAsync(deadline.Token));
                await listening;
                Assert.Equal(2,store.Lookups);
                Assert.Equal((store.Tenant,store.Message,Recipient,RecipientBounceKind.Hard),Assert.Single(store.Writes));
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
                Assert.Empty(Directory.GetFiles(spool,"*.quarantine"));
                Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(Ct));
            }
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public async Task Snapshot_identity_mismatch_wire_mismatch_and_capacity_never_publish_extra_frames()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-stage-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            File.SetUnixFileMode(spool,mode);
            File.SetUnixFileMode(socket,mode);
            var token=Guid.NewGuid();
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            using var verifier=new HmacRelayAttestationVerifier(Collector,key,clock);
            using var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock,capacity:1);
            var identity=new PostfixRecordIdentity("isolated-lab",QueueId,Guid.NewGuid());
            var envelope=Encoding.ASCII.GetBytes($"*** ENVELOPE RECORDS deferred/{QueueId} ***\n"+
                $"named_attribute: envelope_id={token:N}\nsender: {ReturnPath}\n"+
                $"original_recipient: {Recipient}\nrecipient: {Recipient}\n"+
                $"*** MESSAGE CONTENTS deferred/{QueueId} ***\n*** HEADER EXTRACTED deferred/{QueueId} ***\n"+
                $"*** MESSAGE FILE END deferred/{QueueId} ***\n");
            var outcome=Encoding.ASCII.GetBytes($"recipient={Recipient}\ndsn_orig_rcpt=rfc822;{Recipient}\n"+
                "status=4.2.0\naction=delayed\n\n");
            var wire=RelayAttestationTests.Wire(token,Recipient,"delayed","4.2.0");
            Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageVerifiedSnapshotsAsync(identity,envelope,
                identity with {Generation=Guid.NewGuid()},PostfixOutcomeLog.Defer,outcome,wire,Ct));
            Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageVerifiedSnapshotsAsync(identity,envelope,
                identity,PostfixOutcomeLog.Defer,outcome,RelayAttestationTests.Wire(token),Ct));
            Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageVerifiedAsync(
                new(Guid.NewGuid(),[new(Recipient,DsnAction.Delayed,"4.2.0")]),wire,Ct));
            Assert.Empty(Directory.GetFiles(spool,"*.pending"));
            Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(Ct));
            Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageVerifiedSnapshotsAsync(identity,envelope,
                identity,PostfixOutcomeLog.Defer,outcome,wire,Ct));
            var original=await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(spool,"*.pending")),Ct);
            var authenticated=verifier.Verify(original);
            Assert.NotNull(authenticated);
            Assert.Equal(wire,authenticated.Wire.ToArray());
            Assert.Equal(new DsnRecipient(Recipient,DsnAction.Delayed,"4.2.0"),Assert.Single(authenticated.Evidence.Outcomes));
            Assert.Equal(DsnSpoolEnqueueResult.Full,await pipeline.StageVerifiedAsync(
                new(token,[new(Recipient,DsnAction.Delayed,"4.2.0")]),wire,Ct));
            Assert.Equal(original,await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(spool,"*.pending")),Ct));
            // No socket is bound: this is unconfirmed, never applied or deleted.
            Assert.Equal(DsnSpoolCycleResult.Deferred,await pipeline.RunOneAsync(Ct));
            clock.Advance(301);
            Assert.Equal(DsnSpoolCycleResult.Quarantined,await pipeline.RunOneAsync(Ct));
            Assert.Equal(original,await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(spool,"*.quarantine")),Ct));
            Assert.Empty(Directory.GetFiles(spool,"*.pending"));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public async Task Delivery_pump_retries_quarantines_and_applies_without_parallel_cycles()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-pump-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            File.SetUnixFileMode(spool,mode);
            File.SetUnixFileMode(socket,mode);
            var clock=new Clock();
            var token=Guid.NewGuid();
            var key=RandomNumberGenerator.GetBytes(32);
            using var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock);
            var interval=TimeSpan.FromSeconds(1);
            var evidence=new RelayOutcomeEvidence(token,[new(Recipient,DsnAction.Failed,"5.1.1")]);
            var wire=RelayAttestationTests.Wire(token);
            var zeroInterval=pipeline.RunDeliveryPumpAsync(TimeSpan.Zero,Ct);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>zeroInterval);
            var excessiveInterval=pipeline.RunDeliveryPumpAsync(TimeSpan.FromSeconds(31),Ct);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>excessiveInterval);

            // Invoke Linux-only APIs in the guarded scope; assertion delegates only observe tasks.
            // Start empty, then stage while the single pump is waiting.
            using(var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                var run=pipeline.RunDeliveryPumpAsync(interval,stop.Token);
                try
                {
                    Assert.False(run.IsCompleted);
                    var concurrentPump=pipeline.RunDeliveryPumpAsync(interval,Ct);
                    await Assert.ThrowsAsync<InvalidOperationException>(()=>concurrentPump);
                    var concurrentCycle=pipeline.RunOneAsync(Ct);
                    await Assert.ThrowsAsync<InvalidOperationException>(()=>concurrentCycle);
                    Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageVerifiedAsync(evidence,wire,stop.Token));
                    await WaitUntilAsync(()=>Directory.GetFiles(spool,"*.1.*.pending").Length==1,stop.Token);
                }
                finally
                {
                    stop.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>run);
                }
            }
            // Advance only after the previous run stops. Expiry never signs again.
            clock.Advance(301);
            using(var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                var run=pipeline.RunDeliveryPumpAsync(interval,stop.Token);
                try { await WaitUntilAsync(()=>Directory.GetFiles(spool,"*.quarantine").Length==1,stop.Token); }
                finally
                {
                    stop.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>run);
                }
            }
            Assert.Empty(Directory.GetFiles(spool,"*.pending"));

            // A distinct independently verified report can be delivered after restart.
            var nextToken=Guid.NewGuid();
            using var serverVerifier=new HmacRelayAttestationVerifier(Collector,key,clock);
            var store=new Stub(nextToken){Available=true};
            var parser=new DeliveryStatusReportParser();
            var intake=new AuthenticatedDsnIntake(serverVerifier,new CorrelatedDsnIntake(
                new DsnMimeExtractor(),parser,store,new TrustedDsnApplication(parser,new RecipientBounceService(store))));
            using var channel=DsnLocalChannel.Bind(socket);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageVerifiedAsync(
                new(nextToken,[new(Recipient,DsnAction.Failed,"5.1.1")]),RelayAttestationTests.Wire(nextToken),deadline.Token));
            var listening=channel.AcceptOneAsync(intake.ApplyAsync,deadline.Token);
            var active=pipeline.RunDeliveryPumpAsync(interval,deadline.Token);
            try
            {
                await listening;
                await WaitUntilAsync(()=>Directory.GetFiles(spool,"*.pending").Length==0,deadline.Token);
                Assert.Equal((store.Tenant,store.Message,Recipient,RecipientBounceKind.Hard),Assert.Single(store.Writes));
                Assert.Single(Directory.GetFiles(spool,"*.quarantine"));
            }
            finally
            {
                deadline.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>active);
            }
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public async Task Delivery_pump_propagates_spool_fault_and_releases_run_guard()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-pump-fault-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            File.SetUnixFileMode(spool,mode);
            File.SetUnixFileMode(socket,mode);
            using var pipeline=new DsnCollectorPipeline(Collector,RandomNumberGenerator.GetBytes(32),ReturnPath,spool,socket,new Clock());
            var invalid=Path.Combine(spool,"unexpected");
            await File.WriteAllTextAsync(invalid,"invalid");
            File.SetUnixFileMode(invalid,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var faultedPump=pipeline.RunDeliveryPumpAsync(TimeSpan.FromSeconds(1),deadline.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>faultedPump);
            Assert.True(File.Exists(invalid));
            File.Delete(invalid);
            Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(deadline.Token));
            using var cancelled=new CancellationTokenSource();
            cancelled.Cancel();
            var cancelledPump=pipeline.RunDeliveryPumpAsync(TimeSpan.FromSeconds(1),cancelled.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cancelledPump);
            Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(deadline.Token));
        }
        finally { root.Delete(recursive:true); }
    }

    private static async Task WaitUntilAsync(Func<bool> condition,CancellationToken ct)
    {
        while(!condition()) await Task.Delay(TimeSpan.FromMilliseconds(20),ct);
    }

    private sealed class Stub(Guid token) : IFeedbackCorrelationStore,IRecipientBounceStore
    {
        public Guid Tenant {get;}=Guid.NewGuid();
        public Guid Message {get;}=Guid.NewGuid();
        public bool Available {get;set;}
        public int Lookups {get;private set;}
        public List<(Guid,Guid,string,RecipientBounceKind)> Writes {get;}=[];
        public Task<FeedbackCorrelation?> ResolveAsync(Guid requested,CancellationToken ct)
        {
            Lookups++;
            Assert.Equal(token,requested);
            return Task.FromResult<FeedbackCorrelation?>(Available?new(Tenant,Message,[Recipient]):null);
        }
        public Task<BounceRecordStatus> RecordAsync(Guid tenant,Guid message,string recipient,RecipientBounceKind kind,CancellationToken ct)
        {
            Writes.Add((tenant,message,recipient,kind));
            return Task.FromResult(BounceRecordStatus.Recorded);
        }
    }
}
