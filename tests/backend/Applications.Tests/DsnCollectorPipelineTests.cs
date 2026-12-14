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
    public async Task Retained_outcome_staging_requires_exact_validated_slot_and_survives_restart()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-retained-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var source=root.CreateSubdirectory("generation").FullName;
            var otherSpool=root.CreateSubdirectory("other-spool").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            var privateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            foreach(var path in new[]{spool,socket,source,otherSpool}) File.SetUnixFileMode(path,mode);
            var token=Guid.NewGuid();
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            var identity=new PostfixRecordIdentity("isolated-lab",QueueId,Guid.NewGuid());
            var envelope=Encoding.ASCII.GetBytes($"*** ENVELOPE RECORDS deferred/{QueueId} ***\n"+
                $"named_attribute: envelope_id={token:N}\nsender: {ReturnPath}\n"+
                $"original_recipient: {Recipient}\nrecipient: {Recipient}\n"+
                $"*** HEADER EXTRACTED deferred/{QueueId} ***\n*** MESSAGE FILE END deferred/{QueueId} ***\n");
            byte[] Outcome(string status)=>Encoding.ASCII.GetBytes($"recipient={Recipient}\noriginal_recipient={Recipient}\n"+
                $"status={status}\naction=failed\n\n");
            var wire=RelayAttestationTests.Wire(token,Recipient,"failed","5.1.1");
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Outcome("5.7.1")));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,1,Outcome("5.1.1")));
            }
            var before=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock").ToDictionary(x=>x,File.ReadAllBytes);
            using var verifier=new HmacRelayAttestationVerifier(Collector,key,clock);
            using var storeLedger=new PostfixGenerationLedger(source,ReturnPath);
            byte[] initial;
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock,capacity:1))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity with {Generation=Guid.NewGuid()},token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,Guid.NewGuid(),PostfixOutcomeLog.Bounce,1,wire,Ct));
                foreach(var slot in new[]{-1,0,2,3})
                    Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                        identity,token,PostfixOutcomeLog.Bounce,slot,wire,Ct));
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Defer,1,wire,Ct));
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,RelayAttestationTests.Wire(Guid.NewGuid(),Recipient,"failed","5.1.1"),Ct));
                using(var wrongPath=new DsnCollectorPipeline(Collector,key,"other@lab.test",otherSpool,socket,clock))
                {
                    Assert.Equal(DsnSpoolEnqueueResult.Rejected,await wrongPath.StageRetainedOutcomeAsync(storeLedger,
                        identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                    Assert.Empty(Directory.GetFiles(otherSpool,"*.pending"));
                }
                var temporary=Path.Combine(source,$"{Guid.NewGuid():N}.binding.tmp");
                File.WriteAllBytes(temporary,[1]);
                File.SetUnixFileMode(temporary,privateFile);
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.True(File.Exists(temporary));
                var held=Path.ChangeExtension(temporary,".held");
                File.Move(temporary,held);
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                File.Delete(held); // Synthetic fixture cleanup only.
                var selected=Path.Combine(source,$"{identity.Generation:N}.bounce.1.outcome");
                File.WriteAllBytes(selected,[1]);
                var corrupt=pipeline.StageRetainedOutcomeAsync(storeLedger,identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct);
                await Assert.ThrowsAsync<InvalidOperationException>(()=>corrupt);
                Assert.Equal(new byte[]{1},File.ReadAllBytes(selected));
                File.WriteAllBytes(selected,before[selected]);
                using(var stop=new CancellationTokenSource())
                {
                    stop.Cancel();
                    var cancelled=pipeline.StageRetainedOutcomeAsync(storeLedger,identity,token,PostfixOutcomeLog.Bounce,1,wire,stop.Token);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cancelled);
                }
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                initial=File.ReadAllBytes(Assert.Single(Directory.GetFiles(spool,"*.pending")));
                var authenticated=verifier.Verify(initial);
                Assert.NotNull(authenticated);
                Assert.Equal(wire,authenticated.Wire.ToArray());
                Assert.Equal(new DsnRecipient(Recipient,DsnAction.Failed,"5.1.1"),Assert.Single(authenticated.Evidence.Outcomes));
                clock.Advance(1);
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(DsnSpoolEnqueueResult.Full,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,0,RelayAttestationTests.Wire(token,Recipient,"failed","5.7.1"),Ct));
                Assert.Equal(initial,File.ReadAllBytes(Assert.Single(Directory.GetFiles(spool,"*.pending"))));
            }
            // Reopen the spool, retaining the exact original signed packet despite
            // a new timestamp and a new process-local producer instance.
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock,capacity:1))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(initial,File.ReadAllBytes(Assert.Single(Directory.GetFiles(spool,"*.pending"))));
            }
            // Independent disposable spool: exercise retry, expiry and quarantine
            // without altering the pending report used by the delivery test.
            var retryClock=new Clock();
            byte[] retryPacket;
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,otherSpool,socket,retryClock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                retryPacket=File.ReadAllBytes(Assert.Single(Directory.GetFiles(otherSpool,"*.pending")));
                Assert.Equal(DsnSpoolCycleResult.Deferred,await pipeline.RunOneAsync(Ct));
                var attempted=Assert.Single(Directory.GetFiles(otherSpool,"*.1.*.pending"));
                retryClock.Advance(1);
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(attempted,Assert.Single(Directory.GetFiles(otherSpool,"*.pending")));
                Assert.Equal(retryPacket,File.ReadAllBytes(attempted));
            }
            retryClock.Advance(301);
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,otherSpool,socket,retryClock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(DsnSpoolCycleResult.Quarantined,await pipeline.RunOneAsync(Ct));
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(retryPacket,File.ReadAllBytes(Assert.Single(Directory.GetFiles(otherSpool,"*.quarantine"))));
                Assert.Empty(Directory.GetFiles(otherSpool,"*.pending"));
                // Different exact report remains eligible, even for the same token.
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageRetainedOutcomeAsync(storeLedger,
                    identity,token,PostfixOutcomeLog.Bounce,0,RelayAttestationTests.Wire(token,Recipient,"failed","5.7.1"),Ct));
            }
            var pending=Assert.Single(Directory.GetFiles(otherSpool,"*.pending"));
            var parts=Path.GetFileName(pending).Split('.');
            var wrong=Path.Combine(otherSpool,"r"+new string('F',64)+"."+string.Join('.',parts.Skip(1)));
            File.Move(pending,wrong); // Synthetic filename corruption only.
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,otherSpool,socket,retryClock))
            {
                Assert.Equal(DsnSpoolCycleResult.Quarantined,await pipeline.RunOneAsync(Ct));
                Assert.Empty(Directory.GetFiles(otherSpool,"*.pending"));
                Assert.Equal(2,Directory.GetFiles(otherSpool,"*.quarantine").Length);
            }
            storeLedger.Dispose();
            var store=new Stub(token){Available=true};
            var parser=new DeliveryStatusReportParser();
            var intake=new AuthenticatedDsnIntake(verifier,new CorrelatedDsnIntake(
                new DsnMimeExtractor(),parser,store,new TrustedDsnApplication(parser,new RecipientBounceService(store))));
            using var channel=DsnLocalChannel.Bind(socket);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock))
            {
                Assert.Equal(initial,File.ReadAllBytes(Assert.Single(Directory.GetFiles(spool,"*.pending"))));
                var listening=channel.AcceptOneAsync(intake.ApplyAsync,deadline.Token);
                Assert.Equal(DsnSpoolCycleResult.Applied,await pipeline.RunOneAsync(deadline.Token));
                await listening;
                Assert.Equal((store.Tenant,store.Message,Recipient,RecipientBounceKind.Hard),Assert.Single(store.Writes));
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
            }
            var receipt=Assert.Single(Directory.GetFiles(spool,"*.applied"));
            var receiptBytes=File.ReadAllBytes(receipt);
            Assert.Equal(198,receiptBytes.Length);
            Assert.Equal(privateFile,File.GetUnixFileMode(receipt));
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock))
            {
                clock.Advance(301);
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(ledger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(Ct));
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
                Assert.Equal(receiptBytes,File.ReadAllBytes(receipt));
            }
            var receiptArchive=root.CreateSubdirectory("receipt-archive").FullName;
            File.SetUnixFileMode(receiptArchive,mode);
            var receiptId=Path.GetFileNameWithoutExtension(receipt);
            var receiptCandidate=new DsnReceiptRetentionCandidate(receiptId,clock.GetUtcNow()-DsnCollectorSpool.MinimumReceiptRetention);
            Assert.Equal(DsnReceiptArchiveResult.Stored,DsnCollectorSpool.ArchiveClosedReceipt(
                spool,receiptArchive,clock.GetUtcNow(),receiptCandidate,true));
            Assert.Equal(DsnReceiptRetirementResult.Retired,DsnCollectorSpool.RetireArchivedReceipt(
                spool,receiptArchive,clock.GetUtcNow(),receiptCandidate,true));
            Assert.False(File.Exists(receipt));
            Assert.Equal(receiptBytes,File.ReadAllBytes(Assert.Single(Directory.GetFiles(spool,"*.retired"))));
            Assert.Equal(0,DsnCollectorSpool.Inspect(spool).AppliedReceipts);
            Assert.Equal(1,DsnCollectorSpool.Inspect(spool).RetiredReceipts);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Duplicate,await pipeline.StageRetainedOutcomeAsync(ledger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(Ct));
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
                Assert.Single(store.Writes);
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageRetainedOutcomeAsync(ledger,
                    identity,token,PostfixOutcomeLog.Bounce,0,RelayAttestationTests.Wire(token,Recipient,"failed","5.7.1"),Ct));
            }
            // The distinct pending report was deliberately staged to prove the
            // released slot remains usable. Isolate that synthetic fixture from
            // the subsequent retired-generation rejection checks.
            File.Delete(Assert.Single(Directory.GetFiles(spool,"*.pending")));
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            Assert.Equal(before.Count+1,Directory.GetFiles(source).Length);
            // A retired identity is reserved, not available for fresh attestation.
            var archive=root.CreateSubdirectory("archive").FullName;
            File.SetUnixFileMode(archive,mode);
            var candidate=new PostfixRetentionCandidate(identity.Generation,clock.GetUtcNow()-PostfixGenerationLedger.MinimumRetention);
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,clock.GetUtcNow(),candidate));
            Assert.Equal(PostfixArchiveSealResult.Stored,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,clock.GetUtcNow(),candidate));
            Assert.Equal(PostfixArchiveReservationResult.Stored,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,clock.GetUtcNow(),candidate));
            Assert.Equal(PostfixArchiveRetirementResult.Retired,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,clock.GetUtcNow(),candidate,true));
            var legacyToken=Guid.NewGuid();
            var legacyIdentity=identity with {Generation=Guid.NewGuid(),Instance="legacy-lab"};
            var legacy=Path.Combine(source,$"{legacyIdentity.Generation:N}.binding");
            File.WriteAllBytes(legacy,Encoding.ASCII.GetBytes($"1\n{legacyIdentity.Instance}\n{legacyIdentity.QueueId}\n{legacyIdentity.Generation:N}\n{legacyToken:N}\n{new string('A',64)}\n"));
            File.SetUnixFileMode(legacy,privateFile);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            using(var pipeline=new DsnCollectorPipeline(Collector,key,ReturnPath,spool,socket,clock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(ledger,
                    identity,token,PostfixOutcomeLog.Bounce,1,wire,Ct));
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageRetainedOutcomeAsync(ledger,
                    legacyIdentity,legacyToken,PostfixOutcomeLog.Bounce,0,RelayAttestationTests.Wire(legacyToken),Ct));
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
            }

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
