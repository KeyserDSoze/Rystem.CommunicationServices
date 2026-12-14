using System.Diagnostics;
using Rystem.CommunicationServices.Applications.Email;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class PostfixSnapshotEvidenceTests
{
    private const string QueueId="4XkQ2p1sGxz3dT9";
    private const string ReturnPath="feedback@lab.test";
    private const string Recipient="recipient@example.net";
    private const string Other="other@example.net";
    private static PostfixRecordIdentity Identity()=>new("relay-lab",QueueId,Guid.NewGuid());
    private static byte[] Bytes(string value)=>Encoding.ASCII.GetBytes(value);
    private static string Envelope(Guid token)=>$"""
        *** ENVELOPE RECORDS deferred/{QueueId} ***
        message_size: 1000 300 2 0 1000 0
        message_arrival_time: Tue Dec  8 10:00:00 2026
        create_time: Tue Dec  8 10:00:00 2026
        named_attribute: envelope_id={token:N}
        named_attribute: ret_flags=2
        sender: {ReturnPath}
        named_attribute: notify_flags=6
        original_recipient: {Recipient}
        recipient: {Recipient}
        original_recipient: {Other}
        recipient: {Other}
        *** HEADER EXTRACTED deferred/{QueueId} ***
        *** MESSAGE FILE END deferred/{QueueId} ***

        """;
    private static string Log(string recipient=Recipient,string action="failed",string status="5.1.1")=>$"""
        recipient={recipient}
        original_recipient={recipient}
        offset=123
        status={status}
        action={action}
        reason=synthetic reason, not evidence


        """;

    [Fact]
    public void Generation_ledger_persists_exact_binding_and_rejects_reuse_or_conflict()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath,2))
            {
                Assert.False(ledger.Matches(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.Register(identity,Guid.NewGuid(),envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,ledger.Register(identity,token,envelope));
                Assert.ThrowsAny<IOException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
                var changed=Bytes(Envelope(token).Replace("message_size: 1000","message_size: 2000",StringComparison.Ordinal));
                Assert.False(ledger.Matches(identity,token,changed));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(identity,token,changed));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(identity with {Generation=Guid.NewGuid()},token,envelope));
                var otherToken=Guid.NewGuid();
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(identity with {Generation=Guid.NewGuid()},otherToken,Bytes(Envelope(otherToken))));
                var other=identity with {Instance="other-relay",Generation=Guid.NewGuid()};
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(other,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(other,otherToken,Bytes(Envelope(otherToken))));
                Assert.Equal(PostfixGenerationRegistration.Full,ledger.Register(
                    other with {Instance="third-relay",Generation=Guid.NewGuid()},Guid.ParseExact("11111111111111111111111111111111","N"),
                    Bytes(Envelope(Guid.ParseExact("11111111111111111111111111111111","N")))));
            }
            using var reopened=new PostfixGenerationLedger(root.FullName,ReturnPath,2);
            Assert.True(reopened.Matches(identity,token,envelope));
            Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,reopened.Register(identity,token,envelope));
            Assert.Equal(2,Directory.GetFiles(root.FullName,"*.binding").Length);
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_full_density_scan_validates_every_outcome_and_never_mutates_evidence()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-density-");
        try
        {
            var source=root.FullName;
            File.SetUnixFileMode(source,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            void WritePrivate(string path,byte[] content)
            {
                File.WriteAllBytes(path,content);
                if(OperatingSystem.IsLinux()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            }
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var closure=now-PostfixGenerationLedger.MinimumRetention;
            var ticks=closure.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var first=Guid.NewGuid();
            var firstToken=Guid.NewGuid();
            // Disposable canonical fixtures: all current bindings and all six outcome
            // slots, not thousands of repeated full-ledger registration operations.
            for(var i=0;i<PostfixGenerationLedger.MaximumEntries;i++)
            {
                var generation=i==0?first:Guid.NewGuid();
                var token=i==0?firstToken:Guid.NewGuid();
                var envelope=Envelope(token);
                var digest=Convert.ToHexString(SHA256.HashData(Bytes(envelope)));
                WritePrivate(Path.Combine(source,$"{generation:N}.binding"),
                    Bytes($"2\ndensity-live-{i}\n{QueueId}\n{generation:N}\n{token:N}\n{digest}\n"+envelope));
                foreach(var kind in new[]{PostfixOutcomeLog.Bounce,PostfixOutcomeLog.Defer})
                    for(var slot=0;slot<PostfixGenerationLedger.MaximumOutcomesPerKind;slot++)
                    {
                        var kindName=kind==PostfixOutcomeLog.Bounce?"bounce":"defer";
                        var slotName=slot==0?kindName:kindName+"."+slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var action=kind==PostfixOutcomeLog.Bounce?"failed":"delayed";
                        var status=(kind==PostfixOutcomeLog.Bounce?"5":"4")+".2."+slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var outcome=Log(action:action,status:status);
                        var outcomeDigest=Convert.ToHexString(SHA256.HashData(Bytes(outcome)));
                        WritePrivate(Path.Combine(source,$"{generation:N}.{slotName}.outcome"),
                            Bytes($"{(slot==0?"1":"2")}\n{generation:N}\n{token:N}\n{digest}\n{slotName}\n{outcomeDigest}\n"+outcome));
                    }
            }
            var fixtureDigest=new string('A',64);
            for(var i=0;i<PostfixGenerationLedger.MaximumRetiredGenerations;i++)
            {
                var generation=Guid.NewGuid();
                var body=$"1\ndensity-retired-{i}\n{QueueId}\n{generation:N}\n{Guid.NewGuid():N}\n{fixtureDigest}\n"+
                    $"1\n{generation:N}\n{ticks}\n{fixtureDigest}\n";
                WritePrivate(Path.Combine(source,$"{generation:N}.retired"),
                    Bytes(body+Convert.ToHexString(SHA256.HashData(Bytes(body)))+"\n"));
            }
            var before=Directory.GetFiles(source).ToDictionary(x=>x,File.ReadAllBytes);
            var logicalBytes=before.Where(x=>x.Key.EndsWith(".binding",StringComparison.Ordinal) ||
                x.Key.EndsWith(".outcome",StringComparison.Ordinal)).Sum(x=>(long)x.Value.Length);
            var inventory=PostfixGenerationLedger.Inspect(source,ReturnPath);
            Assert.Equal(PostfixGenerationLedger.MaximumEntries,inventory.OriginalBindings);
            Assert.Equal(0,inventory.LegacyBindings);
            Assert.Equal(PostfixGenerationLedger.MaximumEntries*2*PostfixGenerationLedger.MaximumOutcomesPerKind,inventory.OutcomeSnapshots);
            Assert.Equal(PostfixGenerationLedger.MaximumRetiredGenerations,inventory.RetiredGenerations);
            Assert.Equal(logicalBytes,inventory.CommittedBytes);
            Assert.Empty(inventory.UncertainFiles);
            var identity=new PostfixRecordIdentity("density-live-0",QueueId,first);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(Bytes(Envelope(firstToken)),ledger.ReadOriginal(identity,firstToken));
                Assert.Equal(Bytes(Log(action:"delayed",status:"4.2.2")),ledger.ReadOutcome(identity,firstToken,PostfixOutcomeLog.Defer,2));
            }
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            var selected=Path.Combine(source,$"{first:N}.defer.1.outcome");
            var original=before[selected];
            File.Delete(selected); // Synthetic fixture gap.
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            WritePrivate(selected,original);
            // Recompute the inner digest for a duplicate payload in a different
            // canonical slot; only the full history validation can reject it.
            var payload=Log(action:"delayed",status:"4.2.0");
            var digest0=Convert.ToHexString(SHA256.HashData(Bytes(Envelope(firstToken))));
            var outcomeDigest0=Convert.ToHexString(SHA256.HashData(Bytes(payload)));
            var duplicate=Bytes($"2\n{first:N}\n{firstToken:N}\n{digest0}\ndefer.1\n{outcomeDigest0}\n"+payload);
            WritePrivate(selected,duplicate);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            Assert.Equal(duplicate,File.ReadAllBytes(selected));
            WritePrivate(selected,original);
            var corrupted=(byte[])original.Clone();
            corrupted[^2]^=1;
            WritePrivate(selected,corrupted);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            Assert.Equal(corrupted,File.ReadAllBytes(selected));
            WritePrivate(selected,original);
            Assert.Equal(logicalBytes,PostfixGenerationLedger.Inspect(source,ReturnPath).CommittedBytes);
            Assert.Equal(before.Count+1,Directory.GetFiles(source).Length); // Only the owner lock was created.
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_capacity_boundaries_preserve_live_and_retired_identity_guards()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-capacity-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
            }
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveSealResult.Stored,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveReservationResult.Stored,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            var archivePath=Assert.Single(Directory.GetFiles(archive));
            var archiveBytes=File.ReadAllBytes(archivePath);
            var before=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock").ToDictionary(x=>x,File.ReadAllBytes);
            // Synthetic canonical legacy records and tombstones only. Populate the
            // real limits directly instead of doing thousands of quadratic scans.
            var digest=new string('A',64);
            for(var i=1;i<PostfixGenerationLedger.MaximumEntries;i++)
            {
                var generation=Guid.NewGuid();
                var header=$"1\nlive-fixture-{i}\n{QueueId}\n{generation:N}\n{Guid.NewGuid():N}\n{digest}\n";
                var path=Path.Combine(source,$"{generation:N}.binding");
                File.WriteAllBytes(path,Bytes(header));
                File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            }
            var retiredToken=Guid.NewGuid();
            var retiredGeneration=Guid.NewGuid();
            var retiredIdentity=new PostfixRecordIdentity("retired-fixture-0",QueueId,retiredGeneration);
            string WriteRetired(int index,Guid generation,Guid feedbackToken)
            {
                var path=Path.Combine(source,$"{generation:N}.retired");
                var body=$"1\nretired-fixture-{index}\n{QueueId}\n{generation:N}\n{feedbackToken:N}\n{digest}\n"+
                    $"1\n{generation:N}\n{candidate.ClosedAt.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n{digest}\n";
                File.WriteAllBytes(path,Bytes(body+Convert.ToHexString(SHA256.HashData(Bytes(body)))+"\n"));
                if(OperatingSystem.IsLinux()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                return path;
            }
            WriteRetired(0,retiredGeneration,retiredToken);
            string lastPath="";
            for(var i=1;i<PostfixGenerationLedger.MaximumRetiredGenerations;i++)
                lastPath=WriteRetired(i,Guid.NewGuid(),Guid.NewGuid());
            var lastBytes=File.ReadAllBytes(lastPath);
            var full=PostfixGenerationLedger.Inspect(source,ReturnPath);
            Assert.Equal(PostfixGenerationLedger.MaximumEntries,full.OriginalBindings);
            Assert.Equal(PostfixGenerationLedger.MaximumRetiredGenerations,full.RetiredGenerations);
            Assert.Equal(PostfixGenerationLedger.MaximumEntries-1,full.LegacyBindings);
            var nextToken=Guid.NewGuid();
            var next=identity with {Generation=Guid.NewGuid(),Instance="new-relay"};
            var nextEnvelope=Bytes(Envelope(nextToken));
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Full,ledger.Register(next,nextToken,nextEnvelope));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(retiredIdentity,retiredToken,Bytes(Envelope(retiredToken))));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(next,retiredToken,Bytes(Envelope(retiredToken))));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(next with {Generation=retiredGeneration},nextToken,nextEnvelope));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(next with {Instance=retiredIdentity.Instance},nextToken,nextEnvelope));
            }
            Assert.Equal(PostfixArchiveRetirementResult.Full,
                PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            Assert.Equal(archiveBytes,File.ReadAllBytes(archivePath));
            var overflow=WriteRetired(PostfixGenerationLedger.MaximumRetiredGenerations,Guid.NewGuid(),Guid.NewGuid());
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(source,ReturnPath).Dispose());
            Assert.True(File.Exists(overflow));
            File.Delete(overflow); // Synthetic fixture cleanup, never production policy.
            var excessGeneration=Guid.NewGuid();
            var excess=Path.Combine(source,$"{excessGeneration:N}.binding");
            File.WriteAllBytes(excess,Bytes($"1\nlive-overflow\n{QueueId}\n{excessGeneration:N}\n{Guid.NewGuid():N}\n{digest}\n"));
            File.SetUnixFileMode(excess,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            Assert.True(File.Exists(excess));
            File.Delete(excess);
            // Only remove an artificial fixture entry to exercise the exact boundary.
            File.Delete(lastPath);
            Assert.Equal(PostfixArchiveRetirementResult.Retired,
                PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            var retired=Path.Combine(source,$"{identity.Generation:N}.retired");
            var marker=Path.ChangeExtension(retired,".retiring");
            File.Move(retired,marker);
            File.WriteAllBytes(lastPath,lastBytes);
            File.SetUnixFileMode(lastPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,true));
            Assert.True(File.Exists(marker));
            Assert.True(File.Exists(lastPath));
            File.Delete(lastPath);
            Assert.Equal(PostfixArchiveRetirementResult.Retired,
                PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,true));
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(next,nextToken,nextEnvelope));
                var extraToken=Guid.NewGuid();
                Assert.Equal(PostfixGenerationRegistration.Full,ledger.Register(next with {Generation=Guid.NewGuid(),Instance="another-relay"},extraToken,Bytes(Envelope(extraToken))));
            }
            var final=PostfixGenerationLedger.Inspect(source,ReturnPath);
            Assert.Equal(PostfixGenerationLedger.MaximumEntries,final.OriginalBindings);
            Assert.Equal(PostfixGenerationLedger.MaximumRetiredGenerations,final.RetiredGenerations);
            Assert.Equal(archiveBytes,File.ReadAllBytes(archivePath));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_retirement_recovery_checks_all_residuals_and_unrelated_state_before_removal()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-recovery-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
            }
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveSealResult.Stored,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveReservationResult.Stored,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            var before=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock").ToDictionary(x=>x,File.ReadAllBytes);
            Assert.Equal(PostfixArchiveRetirementResult.Retired,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            var retired=Assert.Single(Directory.GetFiles(source),x=>Path.GetFileName(x)!=".generation.lock");
            var tombstone=File.ReadAllBytes(retired);
            var marker=Path.ChangeExtension(retired,".retiring");
            File.Move(retired,marker);
            // Simulate interruption after deleting an outcome but before removing
            // the remaining original, receipt and reservation.
            foreach(var pair in before.Where(x=>!x.Key.EndsWith(".outcome",StringComparison.Ordinal)))
            {
                File.WriteAllBytes(pair.Key,pair.Value);
                File.SetUnixFileMode(pair.Key,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            }
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(source,ReturnPath).Dispose());
            Assert.Equal(PostfixArchiveRetirementResult.Rejected,
                PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,false));
            var binding=Assert.Single(Directory.GetFiles(source,"*.binding"));
            File.WriteAllText(binding,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,true));
            Assert.True(File.Exists(marker));
            Assert.True(File.Exists(binding));
            Assert.True(File.Exists(Path.Combine(source,$"{identity.Generation:N}.receipt")));
            File.WriteAllBytes(binding,before[binding]);
            var unknown=Path.Combine(source,"unknown");
            File.WriteAllBytes(unknown,[1]);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,true));
            Assert.Equal(before[binding],File.ReadAllBytes(binding));
            File.Delete(unknown);
            var partial=marker+".tmp";
            File.Move(marker,partial);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,true));
            File.Move(partial,marker);
            Assert.Equal(PostfixArchiveRetirementResult.Retired,
                PostfixGenerationLedger.RecoverInterruptedRetirement(source,ReturnPath,archive,now,candidate,true));
            Assert.Equal(tombstone,File.ReadAllBytes(retired));
            Assert.False(File.Exists(marker));
            Assert.False(File.Exists(binding));
            Assert.Equal(1,PostfixGenerationLedger.Inspect(source,ReturnPath).RetiredGenerations);
            using var reopened=new PostfixGenerationLedger(source,ReturnPath);
            Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity,token,envelope));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_archive_retirement_reclaims_live_capacity_but_never_reuses_identity()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-retire-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath,1))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            }
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveSealResult.Stored,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveRetirementResult.Rejected,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            Assert.Equal(PostfixArchiveReservationResult.Stored,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            var archivePath=Assert.Single(Directory.GetFiles(archive));
            var archiveBytes=File.ReadAllBytes(archivePath);
            var before=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock").ToDictionary(x=>x,File.ReadAllBytes);
            Assert.Equal(PostfixArchiveRetirementResult.Rejected,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,false));
            var corrupt=(byte[])archiveBytes.Clone();
            corrupt[^1]^=1;
            File.WriteAllBytes(archivePath,corrupt);
            Assert.Equal(PostfixArchiveRetirementResult.Conflict,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            File.WriteAllBytes(archivePath,archiveBytes);
            Assert.Equal(PostfixArchiveRetirementResult.Retired,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            Assert.Equal(PostfixArchiveRetirementResult.AlreadyRetired,PostfixGenerationLedger.RetireArchivedGeneration(source,ReturnPath,archive,now,candidate,true));
            Assert.Equal(archiveBytes,File.ReadAllBytes(archivePath));
            var retired=Assert.Single(Directory.GetFiles(source),x=>Path.GetFileName(x)!=".generation.lock");
            Assert.EndsWith(".retired",retired,StringComparison.Ordinal);
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(retired));
            Assert.True(new FileInfo(retired).Length<before.Sum(x=>x.Value.Length));
            var inventory=PostfixGenerationLedger.Inspect(source,ReturnPath);
            Assert.Equal(0,inventory.OriginalBindings);
            Assert.Equal(0,inventory.OutcomeSnapshots);
            Assert.Equal(0,inventory.SealedGenerations);
            Assert.Equal(0,inventory.ReservedGenerations);
            Assert.Equal(1,inventory.RetiredGenerations);
            Assert.Equal(0L,inventory.CommittedBytes);
            using(var reopened=new PostfixGenerationLedger(source,ReturnPath,1))
            {
                Assert.Null(reopened.ReadOriginal(identity,token));
                Assert.Null(reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce));
                Assert.False(reopened.Matches(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Rejected,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity with {Generation=Guid.NewGuid(),Instance="other-relay"},token,envelope));
                var nextToken=Guid.NewGuid();
                var nextEnvelope=Bytes(Envelope(nextToken));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity with {Generation=Guid.NewGuid()},nextToken,nextEnvelope));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity with {Instance="other-relay"},nextToken,nextEnvelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,reopened.Register(identity with {Generation=Guid.NewGuid(),Instance="other-relay"},nextToken,nextEnvelope));
            }
            var tombstone=File.ReadAllBytes(retired);
            var marker=Path.ChangeExtension(retired,".retiring");
            File.Move(retired,marker);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(source,ReturnPath).Dispose());
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            File.Move(marker,retired);
            var changed=(byte[])tombstone.Clone();
            changed[^2]^=1;
            File.WriteAllBytes(retired,changed);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            File.WriteAllBytes(retired,tombstone);
            Assert.Equal(1,PostfixGenerationLedger.Inspect(source,ReturnPath).RetiredGenerations);
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_archive_reservation_requires_seal_and_preserves_identity_on_restart()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-reserve-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            }
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveReservationResult.Rejected,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveSealResult.Stored,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            var archivePath=Assert.Single(Directory.GetFiles(archive));
            var archiveBytes=File.ReadAllBytes(archivePath);
            var corrupt=(byte[])archiveBytes.Clone();
            corrupt[^1]^=1;
            File.WriteAllBytes(archivePath,corrupt);
            Assert.Equal(PostfixArchiveReservationResult.Conflict,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            Assert.Empty(Directory.GetFiles(source,"*.reservation"));
            File.WriteAllBytes(archivePath,archiveBytes);
            var before=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock").ToDictionary(x=>x,File.ReadAllBytes);
            Assert.Equal(PostfixArchiveReservationResult.Stored,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveReservationResult.AlreadyReserved,PostfixGenerationLedger.ReserveArchivedIdentity(source,ReturnPath,archive,now,candidate));
            var path=Assert.Single(Directory.GetFiles(source,"*.reservation"));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
            var original=File.ReadAllBytes(path);
            var text=Encoding.ASCII.GetString(original);
            Assert.Contains(identity.QueueId,text,StringComparison.Ordinal);
            Assert.Contains(token.ToString("N"),text,StringComparison.Ordinal);
            Assert.Contains(Convert.ToHexString(SHA256.HashData(archiveBytes)),text,StringComparison.Ordinal);
            Assert.DoesNotContain(Recipient,text,StringComparison.Ordinal);
            Assert.Equal(1,PostfixGenerationLedger.Inspect(source,ReturnPath).ReservedGenerations);
            using(var reopened=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(envelope,reopened.ReadOriginal(identity,token));
                Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,reopened.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity with {Generation=Guid.NewGuid()},token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,1,Bytes(Log(status:"5.7.1"))));
            }
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            Assert.Equal(archiveBytes,File.ReadAllBytes(archivePath));
            File.WriteAllText(path,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            File.WriteAllBytes(path,original);
            var receipt=Assert.Single(Directory.GetFiles(source,"*.receipt"));
            var receiptBytes=File.ReadAllBytes(receipt);
            File.Delete(receipt); // Explicit fixture simulates lost receipt.
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(source,ReturnPath).Dispose());
            File.WriteAllBytes(receipt,receiptBytes);
            File.SetUnixFileMode(receipt,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            File.WriteAllBytes(path+".tmp",[1]);
            File.SetUnixFileMode(path+".tmp",UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            Assert.Equal(original,File.ReadAllBytes(path));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_archive_receipt_seals_exact_source_and_survives_restart()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-seal-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var outcome=Bytes(Log());
            var later=Bytes(Log(status:"5.7.1"));
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,outcome));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            }
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            var archivePath=Assert.Single(Directory.GetFiles(archive));
            var original=File.ReadAllBytes(archivePath);
            var corrupt=(byte[])original.Clone();
            corrupt[^1]^=1;
            File.WriteAllBytes(archivePath,corrupt);
            Assert.Equal(PostfixArchiveSealResult.Conflict,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Empty(Directory.GetFiles(source,"*.receipt"));
            File.WriteAllBytes(archivePath,original);
            Assert.Equal(PostfixArchiveSealResult.Rejected,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,
                candidate with {ClosedAt=candidate.ClosedAt.AddTicks(1)}));
            Assert.Equal(PostfixArchiveSealResult.Stored,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            var receipt=Assert.Single(Directory.GetFiles(source,"*.receipt"));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(receipt));
            var retained=File.ReadAllBytes(receipt);
            Assert.Contains(Convert.ToHexString(SHA256.HashData(original)),Encoding.ASCII.GetString(retained),StringComparison.Ordinal);
            Assert.Equal(PostfixArchiveSealResult.AlreadySealed,PostfixGenerationLedger.SealArchivedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(1,PostfixGenerationLedger.Inspect(source,ReturnPath).SealedGenerations);
            using(var reopened=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(envelope,reopened.ReadOriginal(identity,token));
                Assert.Equal(outcome,reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce));
                Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,outcome));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,1,later));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,Bytes(Log(action:"delayed",status:"4.2.0"))));
                Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(identity with {Generation=Guid.NewGuid()},token,envelope));
            }
            var outcomePath=Assert.Single(Directory.GetFiles(source,"*.outcome"));
            var retainedOutcome=File.ReadAllBytes(outcomePath);
            File.Delete(outcomePath); // Fixture simulates lost committed record.
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(source,ReturnPath).Dispose());
            File.WriteAllBytes(outcomePath,retainedOutcome);
            File.SetUnixFileMode(outcomePath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            File.WriteAllText(receipt,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(source,ReturnPath));
            File.WriteAllBytes(receipt,retained);
            File.WriteAllBytes(receipt+".tmp",[1]);
            File.SetUnixFileMode(receipt+".tmp",UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(source,ReturnPath).Dispose());
            Assert.Equal(retained,File.ReadAllBytes(receipt));
            Assert.Equal(original,File.ReadAllBytes(archivePath));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_archive_verification_is_source_independent_and_rejects_rehashed_invalid_records()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-verify-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,Bytes(Envelope(token))));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,1,Bytes(Log(status:"5.7.1"))));
            }
            var expectedBytes=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock").Sum(x=>new FileInfo(x).Length);
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Directory.Delete(source,recursive:true); // Disposable fixture proves independent verification.
            var path=Assert.Single(Directory.GetFiles(archive));
            var original=File.ReadAllBytes(path);
            Assert.Equal(new PostfixArchiveVerification(1,2,expectedBytes),
                PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,identity.Generation));
            Assert.Equal(original,File.ReadAllBytes(path));
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,Guid.NewGuid()));
            var changed=(byte[])original.Clone();
            changed[^1]^=1;
            File.WriteAllBytes(path,changed);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,identity.Generation));
            // Recompute the outer digest: a valid checksum cannot authorize invalid structure.
            changed=(byte[])original.Clone();
            changed[48]=0; // record count
            SHA256.HashData(changed.AsSpan(0,changed.Length-32)).CopyTo(changed,changed.Length-32);
            File.WriteAllBytes(path,changed);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,identity.Generation));
            // Alter the embedded original payload, then recompute only the outer digest.
            changed=(byte[])original.Clone();
            var marker=Bytes("message_size: 1000");
            var offset=changed.AsSpan().IndexOf(marker);
            Assert.True(offset>=0);
            changed[offset+marker.Length-4]=(byte)'2';
            SHA256.HashData(changed.AsSpan(0,changed.Length-32)).CopyTo(changed,changed.Length-32);
            File.WriteAllBytes(path,changed);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,identity.Generation));
            Assert.Equal(changed,File.ReadAllBytes(path));
            File.WriteAllBytes(path,original); // Explicit fixture repair only.
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,"other@lab.test",identity.Generation));
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,identity.Generation));
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            File.WriteAllBytes(path+".tmp",[1]);
            File.SetUnixFileMode(path+".tmp",UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.VerifyArchive(archive,ReturnPath,identity.Generation));
            Assert.Equal(original,File.ReadAllBytes(path));
            Assert.Equal(new byte[]{1},File.ReadAllBytes(path+".tmp"));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_archive_copies_exact_committed_bytes_and_never_retires_source()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-archive-");
        try
        {
            var source=root.CreateSubdirectory("source").FullName;
            var archive=root.CreateSubdirectory("archive").FullName;
            foreach(var privateDirectory in new[]{source,archive})
                File.SetUnixFileMode(privateDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var candidate=new PostfixRetentionCandidate(identity.Generation,now-PostfixGenerationLedger.MinimumRetention);
            using(var ledger=new PostfixGenerationLedger(source,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,Bytes(Log(action:"delayed",status:"4.2.0"))));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            }
            var before=Directory.GetFiles(source).Where(x=>Path.GetFileName(x)!=".generation.lock")
                .ToDictionary(x=>Path.GetFileName(x),File.ReadAllBytes);
            Assert.Equal(PostfixArchiveResult.Rejected,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,
                candidate with {ClosedAt=candidate.ClosedAt.AddTicks(1)}));
            Assert.Empty(Directory.GetFiles(archive));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,source,now,candidate));
            Assert.Equal(PostfixArchiveResult.Stored,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            var path=Assert.Single(Directory.GetFiles(archive));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
            var stored=File.ReadAllBytes(path);
            Assert.Equal(SHA256.HashData(stored.AsSpan(0,stored.Length-32)),stored[^32..]);
            using(var stream=new MemoryStream(stored,0,stored.Length-32))
            using(var reader=new BinaryReader(stream,Encoding.ASCII))
            {
                Assert.Equal("RCSARCH1",Encoding.ASCII.GetString(reader.ReadBytes(8)));
                Assert.Equal(identity.Generation.ToString("N"),Encoding.ASCII.GetString(reader.ReadBytes(32)));
                Assert.Equal(candidate.ClosedAt.UtcDateTime.Ticks,reader.ReadInt64());
                Assert.Equal(before.Count,reader.ReadInt32());
                for(var i=0;i<before.Count;i++)
                {
                    var filename=Encoding.ASCII.GetString(reader.ReadBytes(reader.ReadInt32()));
                    var payload=reader.ReadBytes(reader.ReadInt32());
                    Assert.Equal(before[filename],payload);
                }
                Assert.Equal(stream.Length,stream.Position);
            }
            Assert.Equal(PostfixArchiveResult.AlreadyArchived,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(PostfixArchiveResult.Conflict,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,
                candidate with {ClosedAt=candidate.ClosedAt.AddDays(-1)}));
            Assert.Equal(stored,File.ReadAllBytes(path));
            var tampered=(byte[])stored.Clone();
            tampered[0]^=1;
            File.WriteAllBytes(path,tampered);
            Assert.Equal(PostfixArchiveResult.Conflict,PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(tampered,File.ReadAllBytes(path));
            File.WriteAllBytes(path,stored); // Explicit fixture repair only.
            var partial=path+".tmp";
            File.WriteAllBytes(partial,[1,2]);
            File.SetUnixFileMode(partial,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.ArchiveClosedGeneration(source,ReturnPath,archive,now,candidate));
            Assert.Equal(new byte[]{1,2},File.ReadAllBytes(partial));
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(Path.Combine(source,pair.Key)));
            using var reopened=new PostfixGenerationLedger(source,ReturnPath);
            Assert.Equal(envelope,reopened.ReadOriginal(identity,token));
            Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,reopened.Register(identity,token,envelope));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_retention_assessment_requires_explicit_closure_and_full_hold_period()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-retention-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var recent=identity with {Instance="recent-relay",Generation=Guid.NewGuid()};
            var recentToken=Guid.NewGuid();
            var legacy=identity with {Instance="legacy-relay",Generation=Guid.NewGuid()};
            var legacyToken=Guid.NewGuid();
            var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
            var boundary=now-PostfixGenerationLedger.MinimumRetention;
            var unknown=Guid.NewGuid();
            PostfixRetentionCandidate[] candidates=[new(identity.Generation,boundary),
                new(recent.Generation,boundary.AddTicks(1)),new(legacy.Generation,boundary),new(unknown,boundary)];
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,Bytes(Envelope(token))));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(recent,recentToken,Bytes(Envelope(recentToken))));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,candidates));
            }
            var legacyPath=Path.Combine(root.FullName,$"{legacy.Generation:N}.binding");
            File.WriteAllText(legacyPath,$"1\n{legacy.Instance}\n{legacy.QueueId}\n{legacy.Generation:N}\n{legacyToken:N}\n{Convert.ToHexString(SHA256.HashData(Bytes(Envelope(legacyToken))))}\n");
            File.SetUnixFileMode(legacyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var before=Directory.GetFiles(root.FullName).ToDictionary(x=>x,File.ReadAllBytes);
            var expectedBytes=before.Where(x=>Path.GetFileName(x.Key).StartsWith(identity.Generation.ToString("N"),StringComparison.Ordinal)).Sum(x=>(long)x.Value.Length);
            var plan=PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,candidates);
            Assert.Equal(new PostfixRetentionAssessment(4,1,1,1,0,1,expectedBytes),plan);
            Assert.Equal(before.Count,Directory.GetFiles(root.FullName).Length);
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,[new(identity.Generation,now.AddTicks(1))]));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,[candidates[0],candidates[0]]));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,[new(identity.Generation,boundary.ToOffset(TimeSpan.FromHours(1)))]));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,[]));
            var temporary=Path.Combine(root.FullName,$"{unknown:N}.binding.tmp");
            File.WriteAllBytes(temporary,[1]);
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Equal(new PostfixRetentionAssessment(4,0,1,1,2,0,0),
                PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,candidates));
            Assert.True(PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,unknown));
            Assert.Equal(new PostfixRetentionAssessment(4,0,1,1,2,0,0),
                PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,candidates));
            Assert.True(File.Exists(temporary[..^4]+".held"));
            var committed=Path.Combine(root.FullName,$"{identity.Generation:N}.binding");
            File.WriteAllText(committed,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.AssessRetention(root.FullName,ReturnPath,now,candidates));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_inventory_validates_committed_state_and_lists_uncertain_selectors_without_mutation()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-inventory-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var other=identity with {Instance="other-relay",Generation=Guid.NewGuid()};
            var legacyToken=Guid.NewGuid();
            var legacy=Path.Combine(root.FullName,$"{other.Generation:N}.binding");
            var legacyText=$"1\n{other.Instance}\n{other.QueueId}\n{other.Generation:N}\n{legacyToken:N}\n{Convert.ToHexString(SHA256.HashData(Bytes(Envelope(legacyToken))))}\n";
            File.WriteAllText(legacy,legacyText);
            File.SetUnixFileMode(legacy,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var selection=new PostfixIncompletePublication(identity.Generation,PostfixOutcomeLog.Defer,1);
            var temporary=Path.Combine(root.FullName,$"{identity.Generation:N}.defer.1.outcome.tmp");
            var held=temporary[..^4]+".held";
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,Bytes(Log(action:"delayed",status:"4.2.0"))));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.Inspect(root.FullName,ReturnPath));
            }
            File.WriteAllBytes(temporary,[1,2,3]);
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.True(PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,identity.Generation,PostfixOutcomeLog.Defer,1));
            // An operator conflict is reported, not silently resolved by inspection.
            File.WriteAllBytes(temporary,[4,5]);
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var before=Directory.GetFiles(root.FullName).ToDictionary(x=>x,File.ReadAllBytes);
            var inventory=PostfixGenerationLedger.Inspect(root.FullName,ReturnPath);
            Assert.Equal(2,inventory.OriginalBindings);
            Assert.Equal(1,inventory.LegacyBindings);
            Assert.Equal(1,inventory.OutcomeSnapshots);
            Assert.Equal(before.Where(x=>x.Key.EndsWith(".binding",StringComparison.Ordinal) ||
                x.Key.EndsWith(".outcome",StringComparison.Ordinal)).Sum(x=>(long)x.Value.Length),inventory.CommittedBytes);
            Assert.Equal(1,inventory.HeldFiles);
            Assert.Equal(1,inventory.TemporaryFiles);
            Assert.Equal(5L,inventory.UncertainBytes);
            Assert.Collection(inventory.UncertainFiles,
                x=>Assert.Equal(new PostfixLedgerUncertainFile(selection,false,2),x),
                x=>Assert.Equal(new PostfixLedgerUncertainFile(selection,true,3),x));
            var json=JsonSerializer.Serialize(inventory);
            Assert.DoesNotContain(token.ToString("N"),json,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token.ToString(),json,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(legacyToken.ToString(),json,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(identity.QueueId,json,StringComparison.Ordinal);
            Assert.DoesNotContain(ReturnPath,json,StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(envelope)),json,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(identity.Generation.ToString(),inventory.UncertainFiles[0].ToString(),StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before.Count,Directory.GetFiles(root.FullName).Length);
            foreach(var pair in before) Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.True(File.Exists(held));
            Assert.True(File.Exists(temporary));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_inventory_refuses_unknown_unsafe_and_corrupt_state()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-inventory-refusal-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,Bytes(Envelope(token))));
            var committed=Assert.Single(Directory.GetFiles(root.FullName,"*.binding"));
            var original=File.ReadAllBytes(committed);
            var temporary=Path.Combine(root.FullName,$"{Guid.NewGuid():N}.binding.tmp");
            File.CreateSymbolicLink(temporary,committed);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(root.FullName,ReturnPath));
            File.Delete(temporary);
            File.WriteAllBytes(temporary,[1]);
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(root.FullName,ReturnPath));
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var unknown=Path.Combine(root.FullName,"unknown.tmp");
            File.WriteAllText(unknown,"unknown");
            File.SetUnixFileMode(unknown,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(root.FullName,ReturnPath));
            File.Delete(unknown); // Explicit fixture repair only.
            File.WriteAllText(committed,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.Inspect(root.FullName,ReturnPath));
            Assert.Equal("corrupt",File.ReadAllText(committed));
            Assert.Equal(new byte[]{1},File.ReadAllBytes(temporary));
            File.WriteAllBytes(committed,original);
            var inventory=PostfixGenerationLedger.Inspect(root.FullName,ReturnPath);
            Assert.Equal(1,inventory.OriginalBindings);
            Assert.Equal(1,inventory.TemporaryFiles);
            Assert.Equal(1L,inventory.UncertainBytes);
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_batch_recovery_validates_and_retries_explicit_selections()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-batch-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var original=Bytes(Envelope(token));
            var other=identity with {Generation=Guid.NewGuid(),Instance="other-relay"};
            PostfixIncompletePublication[] selections=[new(identity.Generation,PostfixOutcomeLog.Defer,1),new(other.Generation)];
            var outcome=Path.Combine(root.FullName,$"{identity.Generation:N}.defer.1.outcome.tmp");
            var binding=Path.Combine(root.FullName,$"{other.Generation:N}.binding.tmp");
            void WritePartial(string path,byte[] content)
            {
                File.WriteAllBytes(path,content);
                if(OperatingSystem.IsLinux())
                    File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            }
            var delayed=Bytes(Log(action:"delayed",status:"4.2.0"));
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,original));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,delayed));
                WritePartial(outcome,[1,2,3]);
                WritePartial(binding,[4,5]);
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,selections));
            }
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,[selections[0]]));
            Assert.True(File.Exists(outcome));
            Assert.True(File.Exists(binding));
            Assert.Equal(2,PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,selections));
            Assert.Equal(0,PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,selections));
            Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(outcome[..^4]+".held"));
            Assert.Equal(new byte[]{4,5},File.ReadAllBytes(binding[..^4]+".held"));
            // Simulate prior partial progress with one already-held selection.
            var extra=Path.Combine(root.FullName,$"{identity.Generation:N}.bounce.outcome.tmp");
            WritePartial(extra,[6]);
            Assert.Equal(1,PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,
                [..selections,new(identity.Generation,PostfixOutcomeLog.Bounce)]));
            using var reopened=new PostfixGenerationLedger(root.FullName,ReturnPath);
            Assert.Equal(original,reopened.ReadOriginal(identity,token));
            Assert.Equal(delayed,reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Defer));
            Assert.Null(reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce));
            Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
            var otherToken=Guid.NewGuid();
            Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(other,otherToken,Bytes(Envelope(otherToken))));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_batch_recovery_preflight_does_not_move_any_file_on_refusal()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-batch-refusal-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var first=Guid.NewGuid();
            var second=Guid.NewGuid();
            PostfixIncompletePublication[] selections=[new(first),new(second)];
            var a=Path.Combine(root.FullName,$"{first:N}.binding.tmp");
            var b=Path.Combine(root.FullName,$"{second:N}.binding.tmp");
            File.WriteAllBytes(a,[1]);
            File.SetUnixFileMode(a,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,selections));
            Assert.True(File.Exists(a));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,[selections[0],selections[0]]));
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,[]));
            var oversized=Enumerable.Range(0,PostfixGenerationLedger.MaximumRecoveryBatch+1)
                .Select(_=>new PostfixIncompletePublication(Guid.NewGuid())).ToArray();
            Assert.Throws<ArgumentException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,oversized));
            File.WriteAllBytes(b,[2]);
            File.SetUnixFileMode(b,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,selections));
            Assert.True(File.Exists(a));
            Assert.True(File.Exists(b));
            File.SetUnixFileMode(b,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var collision=b[..^4]+".held";
            File.WriteAllBytes(collision,[3]);
            File.SetUnixFileMode(collision,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncompleteBatch(root.FullName,ReturnPath,selections));
            Assert.Equal(new byte[]{1},File.ReadAllBytes(a));
            Assert.Equal(new byte[]{2},File.ReadAllBytes(b));
            Assert.Equal(new byte[]{3},File.ReadAllBytes(collision));
            Assert.False(File.Exists(a[..^4]+".held"));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_recovery_holds_selected_interrupted_outcome_and_reserves_target()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-recovery-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var delayed=Bytes(Log(action:"delayed",status:"4.2.0"));
            var later=Bytes(Log(action:"delayed",status:"4.4.1"));
            var temporary=Path.Combine(root.FullName,$"{identity.Generation:N}.defer.1.outcome.tmp");
            var uncertain=new byte[]{0,1,2,255};
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,delayed));
                File.WriteAllBytes(temporary,uncertain);
                File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                Assert.Throws<InvalidOperationException>(()=>ledger.ReadOriginal(identity,token));
                Assert.ThrowsAny<IOException>(()=>PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,
                    identity.Generation,PostfixOutcomeLog.Defer,1));
            }
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,Guid.NewGuid()));
            Assert.True(File.Exists(temporary));
            Assert.True(PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,identity.Generation,PostfixOutcomeLog.Defer,1));
            var held=temporary[..^4]+".held";
            Assert.False(File.Exists(temporary));
            Assert.Equal(uncertain,File.ReadAllBytes(held));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(held));
            Assert.False(PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,identity.Generation,PostfixOutcomeLog.Defer,1));
            using var reopened=new PostfixGenerationLedger(root.FullName,ReturnPath);
            Assert.Equal(envelope,reopened.ReadOriginal(identity,token));
            Assert.Equal(delayed,reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Defer));
            Assert.Null(reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Defer,1));
            Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,1,later));
            Assert.Equal(PostfixGenerationRegistration.Rejected,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,2,later));
            Assert.Equal(PostfixGenerationRegistration.Stored,reopened.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
            Assert.Equal(uncertain,File.ReadAllBytes(held));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_recovery_refuses_unsafe_or_unrelated_state_and_holds_original_without_promotion()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-recovery-denied-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var other=identity with {Instance="other-relay",Generation=Guid.NewGuid()};
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
            var committed=Assert.Single(Directory.GetFiles(root.FullName,"*.binding"));
            var original=File.ReadAllBytes(committed);
            var temporary=Path.Combine(root.FullName,$"{other.Generation:N}.binding.tmp");
            var held=temporary[..^4]+".held";
            File.CreateSymbolicLink(temporary,committed);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,other.Generation));
            Assert.Equal(original,File.ReadAllBytes(committed));
            File.Delete(temporary);
            File.WriteAllBytes(temporary,Array.Empty<byte>());
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,other.Generation));
            File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var unknown=Path.Combine(root.FullName,"unknown.tmp");
            File.WriteAllText(unknown,"unrelated");
            File.SetUnixFileMode(unknown,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,other.Generation));
            Assert.False(File.Exists(held));
            File.Delete(unknown); // Explicit fixture repair only.
            File.WriteAllText(committed,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,other.Generation));
            Assert.True(File.Exists(temporary));
            Assert.False(File.Exists(held));
            File.WriteAllBytes(committed,original);
            Assert.True(PostfixGenerationLedger.HoldIncomplete(root.FullName,ReturnPath,other.Generation));
            Assert.Empty(File.ReadAllBytes(held));
            using var reopened=new PostfixGenerationLedger(root.FullName,ReturnPath);
            var otherToken=Guid.NewGuid();
            Assert.Null(reopened.ReadOriginal(other,otherToken));
            Assert.Equal(PostfixGenerationRegistration.Conflict,reopened.Register(other,otherToken,Bytes(Envelope(otherToken))));
            Assert.Equal(envelope,reopened.ReadOriginal(identity,token));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_outcome_history_is_bounded_contiguous_and_preserves_legacy_slot()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-history-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var initial=Bytes(Log(action:"delayed",status:"4.2.0"));
            var next=Bytes(Log(action:"delayed",status:"4.4.1"));
            var final=Bytes(Log(action:"delayed",status:"4.3.0"));
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,Bytes(Envelope(token))));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,1,next));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,initial));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,2,final));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,1,initial));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,1,next));
                Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,1,next));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,1,final));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,2,final));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,3,final));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,-1,final));
                Assert.Null(ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer,3));
                Assert.Null(ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce,1));
            }
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(initial,ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer));
                Assert.Equal(next,ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer,1));
                Assert.Equal(final,ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer,2));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,next));
            }
            var legacy=Assert.Single(Directory.GetFiles(root.FullName,"*.defer.outcome"));
            var later=Assert.Single(Directory.GetFiles(root.FullName,"*.defer.1.outcome"));
            Assert.StartsWith("1\n",File.ReadAllText(legacy),StringComparison.Ordinal);
            Assert.StartsWith("2\n",File.ReadAllText(later),StringComparison.Ordinal);
            File.Delete(later); // Fixture simulates missing earlier capture, not operator policy.
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.Equal(2,Directory.GetFiles(root.FullName,"*.outcome").Length);
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_outcome_history_rejects_slot_swapping_and_replayed_bytes()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-slot-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,Bytes(Envelope(token))));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,1,Bytes(Log(status:"5.7.1"))));
            }
            var first=Assert.Single(Directory.GetFiles(root.FullName,"*.bounce.outcome"));
            var second=Assert.Single(Directory.GetFiles(root.FullName,"*.bounce.1.outcome"));
            var original=File.ReadAllText(first);
            var later=File.ReadAllText(second);
            File.WriteAllText(second,original);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            // Even a syntactically valid slot-specific header cannot duplicate an earlier payload.
            var replay="2"+original[1..].Replace("\nbounce\n","\nbounce.1\n",StringComparison.Ordinal);
            File.WriteAllText(second,replay);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.Equal(replay,File.ReadAllText(second));
            File.WriteAllText(second,later); // Explicit fixture repair only.
            using var reopened=new PostfixGenerationLedger(root.FullName,ReturnPath);
            Assert.Equal(Bytes(Log(status:"5.7.1")),reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce,1));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_ledger_retains_bound_outcomes_and_rejects_replacement()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-outcome-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var delayed=Bytes(Log(action:"delayed",status:"4.2.0"));
            var bounce=Bytes(Log());
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,delayed));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity with {Generation=Guid.NewGuid()},PostfixOutcomeLog.Defer,delayed));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,delayed));
                Assert.Equal(PostfixGenerationRegistration.Rejected,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log("outsider@example.net"))));
                var copy=(byte[])delayed.Clone();
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,copy));
                copy[0]^=1;
                Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,delayed));
                Assert.Equal(PostfixGenerationRegistration.Conflict,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,Bytes(Log(action:"delayed",status:"4.4.1"))));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,bounce));
                Assert.Null(ledger.ReadOutcome(identity,Guid.NewGuid(),PostfixOutcomeLog.Bounce));
            }
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                var retained=ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer);
                Assert.NotNull(retained);
                Assert.Equal(delayed,retained);
                retained[0]^=1;
                Assert.Equal(delayed,ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer));
                Assert.Equal(bounce,ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce));
            }
            var path=Assert.Single(Directory.GetFiles(root.FullName,"*.defer.outcome"));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
            var raw=File.ReadAllText(path);
            var changed=raw.Replace("status=4.2.0","status=4.4.1",StringComparison.Ordinal);
            Assert.NotEqual(raw,changed);
            File.WriteAllText(path,changed);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.Equal(changed,File.ReadAllText(path));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_ledger_orphan_and_partial_outcomes_fail_closed()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-orphan-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,Bytes(Envelope(token))));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
            }
            var path=Assert.Single(Directory.GetFiles(root.FullName,"*.outcome"));
            var partial=path+".tmp";
            File.WriteAllText(partial,"partial");
            File.SetUnixFileMode(partial,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.True(File.Exists(partial));
            File.Delete(partial); // Explicit fixture repair only.
            File.Delete(Assert.Single(Directory.GetFiles(root.FullName,"*.binding")));
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_ledger_retains_exact_original_and_detects_snapshot_tampering()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-original-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var supplied=(byte[])envelope.Clone();
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,supplied));
                supplied[0]^=1;
                Assert.Equal(envelope,ledger.ReadOriginal(identity,token));
                Assert.Null(ledger.ReadOriginal(identity,Guid.NewGuid()));
                Assert.Null(ledger.ReadOriginal(identity with {Generation=Guid.NewGuid()},token));
            }
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                var retained=ledger.ReadOriginal(identity,token);
                Assert.NotNull(retained);
                Assert.Equal(envelope,retained);
                retained[0]^=1;
                Assert.Equal(envelope,ledger.ReadOriginal(identity,token));
                Assert.True(ledger.Matches(identity,token,envelope));
            }
            var path=Assert.Single(Directory.GetFiles(root.FullName,"*.binding"));
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
            var raw=File.ReadAllText(path);
            Assert.StartsWith("2\n",raw,StringComparison.Ordinal);
            // Change a syntactically valid but non-evidentiary envelope field.
            var changed=raw.Replace("message_size: 1000","message_size: 2000",StringComparison.Ordinal);
            Assert.NotEqual(raw,changed);
            File.WriteAllText(path,changed);
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.Equal(changed,File.ReadAllText(path));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_ledger_legacy_binding_remains_digest_only_without_upgrade()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-legacy-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            var path=Path.Combine(root.FullName,$"{identity.Generation:N}.binding");
            var legacy=$"1\n{identity.Instance}\n{identity.QueueId}\n{identity.Generation:N}\n{token:N}\n{Convert.ToHexString(SHA256.HashData(envelope))}\n";
            File.WriteAllText(path,legacy);
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            using var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath);
            Assert.True(ledger.Matches(identity,token,envelope));
            Assert.Null(ledger.ReadOriginal(identity,token));
            Assert.Equal(PostfixGenerationRegistration.AlreadyRegistered,ledger.Register(identity,token,envelope));
            Assert.Equal(legacy,File.ReadAllText(path));
            Assert.Null(ledger.ReadOriginal(identity,token));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Generation_ledger_incomplete_and_corrupt_state_fail_closed_without_deletion()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-generation-fault-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var identity=Identity();
            var token=Guid.NewGuid();
            var envelope=Bytes(Envelope(token));
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                var incomplete=Path.Combine(root.FullName,$"{Guid.NewGuid():N}.binding.tmp");
                File.WriteAllText(incomplete,"partial");
                File.SetUnixFileMode(incomplete,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                Assert.Throws<InvalidOperationException>(()=>ledger.Matches(identity,token,envelope));
            }
            var partial=Assert.Single(Directory.GetFiles(root.FullName,"*.tmp"));
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.True(File.Exists(partial));
            File.Delete(partial); // Explicit fixture repair only.
            var path=Assert.Single(Directory.GetFiles(root.FullName,"*.binding"));
            File.WriteAllText(path,"corrupt");
            Assert.Throws<InvalidOperationException>(()=>new PostfixGenerationLedger(root.FullName,ReturnPath).Dispose());
            Assert.Equal("corrupt",File.ReadAllText(path));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Native_postfix_log_uses_unspaced_fields_and_may_omit_redundant_original_recipient()
    {
        var identity=Identity();
        var token=Guid.NewGuid();
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var envelope=Bytes(Envelope(token));
        // bounce_append_service omits original_recipient if case-insensitively
        // equal. An exact DSN ORCPT plus the exact captured envelope pair is
        // required instead; do not infer equality from a missing field.
        var native=$"""
            recipient={Recipient}
            offset=123
            dsn_orig_rcpt=rfc822;{Recipient}
            notify_flags=6
            status=4.2.0
            action=delayed
            diag_type=smtp
            diag_text=450 4.2.0 synthetic status=5.1.1
            mta_type=dns
            mta_mname=loopback.lab.test
            reason=synthetic reason=ignored


            """;
        var evidence=adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Defer,Bytes(native));
        Assert.NotNull(evidence);
        Assert.Equal(token,evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient(Recipient,DsnAction.Delayed,"4.2.0"),Assert.Single(evidence.Outcomes));
        foreach(var invalid in new[]
        {
            native.Replace($"dsn_orig_rcpt=rfc822;{Recipient}\n","",StringComparison.Ordinal),
            native.Replace($"dsn_orig_rcpt=rfc822;{Recipient}",$"dsn_orig_rcpt=rfc822;{Other}",StringComparison.Ordinal),
            native.Replace($"dsn_orig_rcpt=rfc822;{Recipient}","dsn_orig_rcpt=rfc822;Recipient@example.net",StringComparison.Ordinal),
            native.Replace($"recipient={Recipient}\n",$"recipient={Recipient}\noriginal_recipient={Other}\n",StringComparison.Ordinal),
            native.Replace("status=4.2.0","status=4.2.0\nstatus=5.1.1",StringComparison.Ordinal),
            native.Replace("status=4.2.0","status = 4.2.0",StringComparison.Ordinal),
            native.Replace("reason=synthetic reason=ignored","<recipient@example.net>: legacy diagnostic",StringComparison.Ordinal)
        })
            Assert.Null(adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Defer,Bytes(invalid)));
        var rewritten=Envelope(token).Replace($"original_recipient: {Recipient}", "original_recipient: Recipient@example.net",StringComparison.Ordinal);
        Assert.Null(adapter.Derive(identity,Bytes(rewritten),identity,PostfixOutcomeLog.Defer,Bytes(native)));
    }

    [Fact]
    public async Task Real_postfix_native_bounce_snapshot_is_correlated()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_NATIVE_BOUNCE_DIR") is not { } directory) return;
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var fields=File.ReadAllLines(Path.Combine(directory,"identity.txt"));
        Assert.Equal(3,fields.Length);
        var identity=new PostfixRecordIdentity("isolated-mixed-postfix-lab",fields[0],Guid.Parse(fields[1]));
        var token=Guid.ParseExact(fields[2],"N");
        var envelope=File.ReadAllBytes(Path.Combine(directory,"envelope.txt"));
        var bounce=File.ReadAllBytes(Path.Combine(directory,"bounce.txt"));
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var evidence=adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Bounce,bounce);
        Assert.NotNull(evidence);
        Assert.Equal(token,evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient("first@lab.test",DsnAction.Failed,"5.1.1"),Assert.Single(evidence.Outcomes));
        Assert.Null(adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Defer,bounce));
        Assert.Null(adapter.Derive(identity,envelope,identity with {Generation=Guid.NewGuid()},PostfixOutcomeLog.Bounce,bounce));
        var root=Directory.CreateTempSubdirectory("rystem-native-bounce-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            using(var ledger=new PostfixGenerationLedger(root.FullName,ReturnPath))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,bounce));
            }
            using var reopened=new PostfixGenerationLedger(root.FullName,ReturnPath);
            var retainedEnvelope=reopened.ReadOriginal(identity,token);
            var retainedBounce=reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce);
            Assert.Equal(envelope,retainedEnvelope);
            Assert.Equal(bounce,retainedBounce);
            var retained=adapter.Derive(identity,retainedEnvelope!,identity,PostfixOutcomeLog.Bounce,retainedBounce!);
            Assert.NotNull(retained);
            // Keep the synthetic positive/negative checks, then correlate the actual report.
            var key=RandomNumberGenerator.GetBytes(32);
            using var producer=new HmacRelayAttestationProducer("postfix-lab",key,TimeProvider.System);
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,TimeProvider.System);
            var frame=producer.Create(retained,RelayAttestationTests.Wire(token,"first@lab.test"));
            Assert.NotNull(frame);
            Assert.NotNull(verifier.Verify(frame));
            Assert.Null(producer.Create(retained,RelayAttestationTests.Wire(token,"second@lab.test")));
            var wire=File.ReadAllBytes(Path.Combine(directory,"hard-dsn.eml"));
            var machine=new DsnMimeExtractor().ExtractMachineReport(wire);
            Assert.NotNull(machine);
            var report=new DeliveryStatusReportParser().Parse(machine);
            Assert.NotNull(report);
            Assert.Equal(token.ToString("N"),report.OriginalEnvelopeId);
            Assert.Equal(Assert.Single(retained.Outcomes),Assert.Single(report.Recipients));
            var actual=producer.Create(retained,wire);
            Assert.NotNull(actual);
            Assert.NotNull(verifier.Verify(actual));
            Assert.Null(producer.Create(retained with {FeedbackToken=Guid.NewGuid()},wire));
            Assert.Null(producer.Create(new(token,[new("second@lab.test",DsnAction.Failed,"5.1.1")]),wire));
            await VerifyCollectorProcessAsync(retained,wire,["first@lab.test","second@lab.test"]);
            // Release the ledger owner before the actual supervised collector
            // independently reopens it to stage the captured report.
            reopened.Dispose();
            await VerifyInboxCollectorProcessAsync(root.FullName,identity,token,wire);
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void Real_postfix_deferred_snapshot_is_correlated()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_SNAPSHOT_DIR") is not { } directory) return;
        var identityFields=File.ReadAllLines(Path.Combine(directory,"identity.txt"));
        Assert.Equal(3,identityFields.Length);
        var identity=new PostfixRecordIdentity("isolated-postfix-lab",identityFields[0],Guid.Parse(identityFields[1]));
        var expectedToken=Guid.ParseExact(identityFields[2],"N");
        var envelope=File.ReadAllBytes(Path.Combine(directory,"envelope.txt"));
        var outcome=File.ReadAllBytes(Path.Combine(directory,"defer.txt"));
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var evidence=adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Defer,outcome);
        Assert.NotNull(evidence);
        Assert.Equal(expectedToken,evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient("first@lab.test",DsnAction.Delayed,"4.2.0"),Assert.Single(evidence.Outcomes));
        Assert.Null(adapter.Derive(identity,envelope,identity with {Generation=Guid.NewGuid()},PostfixOutcomeLog.Defer,outcome));
        Assert.Null(adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Bounce,outcome));
        // The outcome is real local Postfix data. The matching DSN MIME is synthetic;
        // no real delay notification or external recipient existence is claimed.
        var wire=RelayAttestationTests.Wire(expectedToken,"first@lab.test","delayed","4.2.0");
        var key=RandomNumberGenerator.GetBytes(32);
        using var producer=new HmacRelayAttestationProducer("postfix-lab",key,TimeProvider.System);
        using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,TimeProvider.System);
        var frame=producer.Create(evidence,wire);
        Assert.NotNull(frame);
        Assert.NotNull(verifier.Verify(frame));
        Assert.Null(producer.Create(evidence,RelayAttestationTests.Wire(expectedToken,"first@lab.test")));
    }

    [Fact]
    public void Real_postfix_permanent_dsn_matches_independent_lab_outcome()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_HARD_SNAPSHOT_DIR") is not { } directory) return;
        var identityFields=File.ReadAllLines(Path.Combine(directory,"identity.txt"));
        Assert.Equal(3,identityFields.Length);
        var token=Guid.ParseExact(identityFields[2],"N");
        var wire=File.ReadAllBytes(Path.Combine(directory,"hard-dsn.eml"));
        var extractor=new DsnMimeExtractor();
        var machine=extractor.ExtractMachineReport(wire);
        Assert.NotNull(machine);
        var report=new DeliveryStatusReportParser().Parse(machine);
        Assert.NotNull(report);
        Assert.Equal(token.ToString("N"),report.OriginalEnvelopeId);
        Assert.Equal(new DsnRecipient("first@lab.test",DsnAction.Failed,"5.1.1"),Assert.Single(report.Recipients));
        // The isolated lab independently observed the controlled 550 and exact
        // original queue delivery-agent outcome before exposing this real DSN.
        // Never derive this evidence from report. No production trust inference.
        var evidence=new RelayOutcomeEvidence(token,[new("first@lab.test",DsnAction.Failed,"5.1.1")]);
        var key=RandomNumberGenerator.GetBytes(32);
        using var producer=new HmacRelayAttestationProducer("postfix-lab",key,TimeProvider.System);
        using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,TimeProvider.System);
        var frame=producer.Create(evidence,wire);
        Assert.NotNull(frame);
        Assert.NotNull(verifier.Verify(frame));
        Assert.Null(producer.Create(evidence with {FeedbackToken=Guid.NewGuid()},wire));
        Assert.Null(producer.Create(new(token,[new("first@lab.test",DsnAction.Delayed,"4.2.0")]),wire));
    }

    [Fact]
    public async Task Real_postfix_permanent_dsn_matches_independent_lab_outcome_through_collector_process()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_HARD_SNAPSHOT_DIR") is not { } directory) return;
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux Postfix lab required.");
        var identityFields=File.ReadAllLines(Path.Combine(directory,"identity.txt"));
        Assert.Equal(3,identityFields.Length);
        // Only the independently verified isolated lab capture supplies this token
        // and fixed local outcome. Never derive them from the DSN itself.
        var token=Guid.ParseExact(identityFields[2],"N");
        var wire=File.ReadAllBytes(Path.Combine(directory,"hard-dsn.eml"));
        var evidence=new RelayOutcomeEvidence(token,[new("first@lab.test",DsnAction.Failed,"5.1.1")]);
        await VerifyCollectorProcessAsync(evidence,wire,["first@lab.test"]);
    }

    private static async Task VerifyInboxCollectorProcessAsync(string ledgerPath,PostfixRecordIdentity identity,Guid token,byte[] wire)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux Postfix lab required.");
        var executable=Environment.GetEnvironmentVariable("POSTFIX_COLLECTOR_EXE")
            ?? throw new InvalidOperationException("Built collector executable required.");
        Assert.True(Path.IsPathFullyQualified(executable));
        var key=RandomNumberGenerator.GetBytes(32);
        var root=Directory.CreateTempSubdirectory("rystem-native-inbox-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var keys=root.CreateSubdirectory("keys").FullName;
            var inbox=root.CreateSubdirectory("inbox").FullName;
            var capture=root.CreateSubdirectory("capture").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            var privateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            foreach(var dir in new[]{spool,socket,keys,inbox,capture}) File.SetUnixFileMode(dir,mode);
            var keyPath=Path.Combine(keys,"key");
            var reportPath=Path.Combine(capture,"report.eml");
            await File.WriteAllBytesAsync(keyPath,key);
            await File.WriteAllBytesAsync(reportPath,wire);
            File.SetUnixFileMode(keyPath,privateFile);
            File.SetUnixFileMode(reportPath,privateFile);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
            async Task<string> PublishAsync()
            {
                var id=Guid.NewGuid().ToString("N");
                var start=new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true};
                foreach(var arg in new[]{"publish-capture",inbox,id,identity.Instance,identity.QueueId,
                    identity.Generation.ToString("N"),token.ToString("N"),"bounce","0",reportPath,
                    "--immutable-report","--confirm-provenance"}) start.ArgumentList.Add(arg);
                using var process=Process.Start(start) ?? throw new InvalidOperationException("Capture publisher failed.");
                try
                {
                    var output=await process.StandardOutput.ReadToEndAsync(timeout.Token);
                    var error=await process.StandardError.ReadToEndAsync(timeout.Token);
                    await process.WaitForExitAsync(timeout.Token);
                    Assert.Equal(0,process.ExitCode);
                    Assert.True(error.Length==0,"Unexpected publisher stderr.");
                    using var document=JsonDocument.Parse(output);
                    Assert.True(document.RootElement.GetProperty("stored").GetBoolean());
                    return id;
                }
                finally
                {
                    if(!process.HasExited) process.Kill(entireProcessTree:true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            Process Run()
            {
                var start=new ProcessStartInfo(executable){UseShellExecute=false};
                foreach(var arg in new[]{"run-inbox","postfix-lab",ReturnPath,spool,socket,keyPath,ledgerPath,
                    inbox,"1","--trust-protected-producer"}) start.ArgumentList.Add(arg);
                return Process.Start(start) ?? throw new InvalidOperationException("Inbox collector failed.");
            }
            async Task StopAsync(Process process)
            {
                if(!process.HasExited) process.Kill(entireProcessTree:true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            var first=await PublishAsync();
            var ready=Path.Combine(inbox,first+".ready");
            var original=await File.ReadAllBytesAsync(ready,timeout.Token);
            var staged=Path.Combine(inbox,first+".staged");
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,TimeProvider.System);
            var store=new LabStore(token,["first@lab.test","second@lab.test"]);
            var parser=new DeliveryStatusReportParser();
            var intake=new AuthenticatedDsnIntake(verifier,new CorrelatedDsnIntake(
                new DsnMimeExtractor(),parser,store,new TrustedDsnApplication(parser,new RecipientBounceService(store))));
            using var channel=DsnLocalChannel.Bind(socket);
            using(var process=Run())
            {
                var listening=channel.AcceptOneAsync(intake.ApplyAsync,timeout.Token);
                try
                {
                    await store.Entered.Task.WaitAsync(timeout.Token);
                    Assert.False(process.HasExited);
                    Assert.False(File.Exists(ready));
                    Assert.Equal(original,await File.ReadAllBytesAsync(staged,timeout.Token));
                    var pending=Assert.Single(Directory.GetFiles(spool,"*.1.*.pending"));
                    var packet=await File.ReadAllBytesAsync(pending,timeout.Token);
                    var authenticated=verifier.Verify(packet);
                    Assert.NotNull(authenticated);
                    Assert.Equal(wire,authenticated.Wire.ToArray());
                    Assert.Equal(token,authenticated.Evidence.FeedbackToken);
                    Assert.Empty(store.Writes);
                    Assert.Empty(Directory.GetFiles(spool,"*.applied"));
                    store.Release.TrySetResult(true);
                    await listening;
                    while(Directory.GetFiles(spool,"*.pending").Length!=0)
                        await Task.Delay(TimeSpan.FromMilliseconds(20),timeout.Token);
                    Assert.Equal((store.Tenant,store.Message,"first@lab.test",RecipientBounceKind.Hard),Assert.Single(store.Writes));
                    Assert.Equal(1,store.Lookups);
                    Assert.Single(Directory.GetFiles(spool,"*.applied"));
                    Assert.Empty(Directory.GetFiles(spool,"*.quarantine"));
                }
                finally
                {
                    store.Release.TrySetResult(true);
                    await StopAsync(process);
                    if(!listening.IsCompleted) timeout.Cancel();
                    try { await listening; }
                    catch(OperationCanceledException) when(timeout.IsCancellationRequested) { }
                }
            }
            var receipt=Assert.Single(Directory.GetFiles(spool,"*.applied"));
            var receiptBytes=await File.ReadAllBytesAsync(receipt,timeout.Token);
            var second=await PublishAsync();
            var secondStaged=Path.Combine(inbox,second+".staged");
            using(var process=Run())
            {
                try
                {
                    while(!File.Exists(secondStaged))
                    {
                        Assert.False(process.HasExited);
                        await Task.Delay(TimeSpan.FromMilliseconds(20),timeout.Token);
                    }
                    Assert.Equal(original,await File.ReadAllBytesAsync(secondStaged,timeout.Token));
                    Assert.Empty(Directory.GetFiles(spool,"*.pending"));
                    Assert.Equal(receiptBytes,await File.ReadAllBytesAsync(receipt,timeout.Token));
                    Assert.Equal(1,store.Lookups);
                }
                finally { await StopAsync(process); }
            }
            Assert.Equal(wire,await File.ReadAllBytesAsync(reportPath,timeout.Token));
            using var reopened=new PostfixGenerationLedger(ledgerPath,ReturnPath);
            Assert.NotNull(reopened.ReadOriginal(identity,token));
            Assert.NotNull(reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            root.Delete(recursive:true);
        }
    }

    private static async Task VerifyCollectorProcessAsync(RelayOutcomeEvidence evidence,byte[] wire,IReadOnlyList<string> originalRecipients)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux Postfix lab required.");
        var executable=Environment.GetEnvironmentVariable("POSTFIX_COLLECTOR_EXE")
            ?? throw new InvalidOperationException("Built collector executable required.");
        Assert.True(Path.IsPathFullyQualified(executable));
        var token=evidence.FeedbackToken;
        var key=RandomNumberGenerator.GetBytes(32);
        var root=Directory.CreateTempSubdirectory("rystem-dsn-real-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var secrets=root.CreateSubdirectory("keys").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            var privateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            foreach(var dir in new[]{spool,socket,secrets}) File.SetUnixFileMode(dir,mode);
            var keyPath=Path.Combine(secrets,"key");
            await File.WriteAllBytesAsync(keyPath,key);
            File.SetUnixFileMode(keyPath,privateFile);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(25));
            byte[] original;
            using(var pipeline=new DsnCollectorPipeline("postfix-lab",key,ReturnPath,spool,socket,TimeProvider.System))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageVerifiedAsync(
                    evidence with {FeedbackToken=Guid.NewGuid()},wire,deadline.Token));
                Assert.Empty(Directory.GetFiles(spool,"*.pending"));
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageVerifiedAsync(evidence,wire,deadline.Token));
                original=await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(spool,"*.pending")),deadline.Token);
            }
            // Simulate an interrupted separate publication; it must not be sent.
            var incomplete=Path.Combine(spool,$"{Guid.NewGuid():N}.0.0.tmp");
            await File.WriteAllBytesAsync(incomplete,[1,2,3],deadline.Token);
            File.SetUnixFileMode(incomplete,privateFile);

            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,TimeProvider.System);
            var store=new LabStore(token,originalRecipients);
            var parser=new DeliveryStatusReportParser();
            var intake=new AuthenticatedDsnIntake(verifier,new CorrelatedDsnIntake(
                new DsnMimeExtractor(),parser,store,new TrustedDsnApplication(parser,new RecipientBounceService(store))));
            using var channel=DsnLocalChannel.Bind(socket);
            var start=new ProcessStartInfo(executable){UseShellExecute=false};
            foreach(var arg in new[]{"postfix-lab",ReturnPath,spool,socket,keyPath,"1"}) start.ArgumentList.Add(arg);
            using var process=Process.Start(start) ?? throw new InvalidOperationException("Collector process failed to start.");
            var listening=channel.AcceptOneAsync(intake.ApplyAsync,deadline.Token);
            try
            {
                // Hold the receiver before persistence returns: no Applied acknowledgement
                // is possible yet and the exact authenticated packet must still be retained.
                await store.Entered.Task.WaitAsync(deadline.Token);
                Assert.False(process.HasExited);
                var pending=Assert.Single(Directory.GetFiles(spool,"*.1.*.pending"));
                Assert.Equal(original,await File.ReadAllBytesAsync(pending,deadline.Token));
                Assert.Empty(store.Writes);
                store.Release.TrySetResult(true);
                await listening;
                while(Directory.GetFiles(spool,"*.pending").Length!=0)
                    await Task.Delay(TimeSpan.FromMilliseconds(20),deadline.Token);
                Assert.Equal((store.Tenant,store.Message,"first@lab.test",RecipientBounceKind.Hard),Assert.Single(store.Writes));
                Assert.Equal(1,store.Lookups);
                Assert.False(File.Exists(incomplete));
                Assert.Equal(new byte[]{1,2,3},await File.ReadAllBytesAsync(
                    Assert.Single(Directory.GetFiles(spool,"*.quarantine")),deadline.Token));
                Assert.False(process.HasExited);
            }
            finally
            {
                deadline.Cancel();
                store.Release.TrySetResult(true);
                try
                {
                    if(!process.HasExited) process.Kill(entireProcessTree:true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally
                {
                    try { await listening; }
                    catch(OperationCanceledException) when(deadline.IsCancellationRequested) { }
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            root.Delete(recursive:true);
        }
    }

    private sealed class LabStore(Guid token,IReadOnlyList<string> originalRecipients) : IFeedbackCorrelationStore,IRecipientBounceStore
    {
        public Guid Tenant {get;}=Guid.NewGuid();
        public Guid Message {get;}=Guid.NewGuid();
        public int Lookups {get;private set;}
        public List<(Guid,Guid,string,RecipientBounceKind)> Writes {get;}=[];
        public TaskCompletionSource<bool> Entered {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FeedbackCorrelation?> ResolveAsync(Guid requested,CancellationToken ct)
        {
            Lookups++;
            Assert.Equal(token,requested);
            return Task.FromResult<FeedbackCorrelation?>(new(Tenant,Message,originalRecipients));
        }

        public async Task<BounceRecordStatus> RecordAsync(Guid tenant,Guid message,string recipient,RecipientBounceKind kind,CancellationToken ct)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            Writes.Add((tenant,message,recipient,kind));
            return BounceRecordStatus.Recorded;
        }
    }

    [Fact]
    public void Envelope_only_postcat_content_marker_is_allowed_but_text_is_not()
    {
        var identity=Identity();
        var token=Guid.NewGuid();
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var envelope=Envelope(token).Replace("*** HEADER EXTRACTED",$"*** MESSAGE CONTENTS deferred/{QueueId} ***\n*** HEADER EXTRACTED",StringComparison.Ordinal);
        Assert.NotNull(adapter.Derive(identity,Bytes(envelope),identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
        Assert.Null(adapter.Derive(identity,Bytes(envelope.Replace("*** HEADER EXTRACTED","Subject: injected\n*** HEADER EXTRACTED",StringComparison.Ordinal)),identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
    }

    [Fact]
    public void Derives_only_from_matching_independent_relay_records_and_can_attest_matching_report()
    {
        var identity=Identity();
        var token=Guid.NewGuid();
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var evidence=adapter.Derive(identity,Bytes(Envelope(token)),identity,PostfixOutcomeLog.Bounce,Bytes(Log()));
        Assert.NotNull(evidence);
        Assert.Equal(token,evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient(Recipient,DsnAction.Failed,"5.1.1"),Assert.Single(evidence.Outcomes));
        Assert.DoesNotContain(Recipient,JsonSerializer.Serialize(evidence),StringComparison.Ordinal);
        var key=RandomNumberGenerator.GetBytes(32);
        using var producer=new HmacRelayAttestationProducer("postfix-lab",key,TimeProvider.System);
        using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,TimeProvider.System);
        var frame=producer.Create(evidence,RelayAttestationTests.Wire(token));
        Assert.NotNull(frame);
        Assert.NotNull(verifier.Verify(frame));
        Assert.Null(producer.Create(evidence,RelayAttestationTests.Wire(token,status:"5.7.1")));
    }

    [Fact]
    public void Reused_queue_id_wrong_instance_or_invalid_capture_identity_is_denied()
    {
        var identity=Identity();
        var token=Guid.NewGuid();
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        foreach(var unrelated in new[]
        {
            identity with {Generation=Guid.NewGuid()},identity with {Instance="foreign"},
            identity with {QueueId="4XkQ2p1sGxz3dT8"},identity with {Generation=Guid.Empty}
        })
            Assert.Null(adapter.Derive(identity,Bytes(Envelope(token)),unrelated,PostfixOutcomeLog.Bounce,Bytes(Log())));
    }

    [Fact]
    public void Queue_rewrites_duplicate_tokens_missing_return_path_and_embedded_message_are_rejected()
    {
        var identity=Identity();
        var token=Guid.NewGuid();
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var envelope=Envelope(token);
        foreach(var invalid in new[]
        {
            envelope.Replace(ReturnPath,"different@lab.test",StringComparison.Ordinal),
            envelope.Replace($"recipient: {Recipient}\n",$"recipient: {Other}\n",StringComparison.Ordinal),
            envelope.Replace($"named_attribute: envelope_id={token:N}",$"named_attribute: envelope_id={token:N}\nnamed_attribute: envelope_id={token:N}",StringComparison.Ordinal),
            envelope.Replace($"named_attribute: envelope_id={token:N}","named_attribute: ignored=value",StringComparison.Ordinal),
            envelope.Replace("*** HEADER EXTRACTED","*** MESSAGE CONTENTS",StringComparison.Ordinal),
            envelope.Replace(QueueId,"WRONGQUEUE",StringComparison.Ordinal)
        })
            Assert.Null(adapter.Derive(identity,Bytes(invalid),identity,PostfixOutcomeLog.Bounce,Bytes(Log())));
    }

    [Fact]
    public void Status_is_derived_from_exact_recipient_and_structured_fields_not_diagnostic_text()
    {
        var identity=Identity();
        var token=Guid.NewGuid();
        var adapter=new PostfixSnapshotEvidence(ReturnPath);
        var envelope=Bytes(Envelope(token));
        var delayed=adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Defer,Bytes(Log(action:"delayed",status:"4.2.0")));
        Assert.NotNull(delayed);
        Assert.Equal(DsnAction.Delayed,Assert.Single(delayed.Outcomes).Action);
        foreach(var invalid in new[]
        {
            Log("outsider@example.net"),Log()+Log(),
            Log().Replace($"original_recipient={Recipient}",$"original_recipient={Other}",StringComparison.Ordinal),
            Log().Replace("status=5.1.1","status=5.1.1\nstatus=5.7.1",StringComparison.Ordinal),
            Log(action:"delayed",status:"5.1.1"),Log(status:"5.01.1"),
            Log().Replace("reason=synthetic reason, not evidence","reason=status=5.1.1\nunknown=injected",StringComparison.Ordinal)
        })
            Assert.Null(adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Bounce,Bytes(invalid)));
        var policy=adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Bounce,Bytes(Log(status:"5.7.1")));
        Assert.NotNull(policy);
        Assert.Equal("5.7.1",Assert.Single(policy.Outcomes).Status);
        Assert.Null(adapter.Derive(identity,envelope,identity,PostfixOutcomeLog.Bounce,new byte[65537]));
    }
}
