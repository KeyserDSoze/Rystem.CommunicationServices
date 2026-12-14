using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DsnCollectorSpoolTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now=new(2026,12,8,10,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>now;
        public void Advance(int seconds)=>now=now.AddSeconds(seconds);
    }

    private static byte[] Packet(byte[] key,Clock clock)
    {
        var token=Guid.NewGuid();
        return RelayAttestationTests.Packet(key,token,RelayAttestationTests.Wire(token),
            clock.GetUtcNow().ToUnixTimeSeconds(),"postfix-lab");
    }

    [Fact]
    public async Task Pending_frame_survives_restart_and_only_confirmed_ack_removes_it()
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-spool-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,clock);
            var packet=Packet(key,clock);
            using(var spool=new DsnCollectorSpool(dir.FullName,verifier,clock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await spool.EnqueueAsync(packet,CancellationToken.None));
                var path=Assert.Single(Directory.GetFiles(dir.FullName,"*.pending"));
                Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
                Assert.Equal(packet,await File.ReadAllBytesAsync(path));
                Assert.ThrowsAny<IOException>(()=>
                {
                    if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
                    using var duplicate=new DsnCollectorSpool(dir.FullName,verifier,clock);
                });
            }
            using(var spool=new DsnCollectorSpool(dir.FullName,verifier,clock))
            {
                var calls=0;
                Assert.Equal(DsnSpoolCycleResult.Deferred,await spool.RunOneAsync((bytes,_) =>
                {
                    Assert.Equal(packet,bytes.ToArray());
                    calls++;
                    return Task.FromResult(DsnDeliveryResult.Unconfirmed);
                },CancellationToken.None));
                Assert.Equal(DsnSpoolCycleResult.Idle,await spool.RunOneAsync((_,_)=>throw new InvalidOperationException(),CancellationToken.None));
                Assert.Equal(1,calls);
            }
            clock.Advance(50);
            using(var spool=new DsnCollectorSpool(dir.FullName,verifier,clock))
            {
                Assert.Equal(DsnSpoolCycleResult.Applied,await spool.RunOneAsync((bytes,_) =>
                {
                    Assert.Equal(packet,bytes.ToArray());
                    return Task.FromResult(DsnDeliveryResult.Applied);
                },CancellationToken.None));
                Assert.Empty(Directory.GetFiles(dir.FullName,"*.pending"));
                Assert.Empty(Directory.GetFiles(dir.FullName,"*.quarantine"));
            }
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public void Receipt_retention_boundary_is_inclusive_and_never_uses_file_times()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-receipt-retention-");
        try
        {
            var directory=root.FullName;
            File.SetUnixFileMode(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var id="r"+new string('A',64);
            var body=System.Text.Encoding.ASCII.GetBytes($"1\n{id}\n{new string('B',64)}\n");
            var bytes=System.Text.Encoding.ASCII.GetBytes(System.Text.Encoding.ASCII.GetString(body)+
                Convert.ToHexString(SHA256.HashData(body))+"\n");
            var path=Path.Combine(directory,id+".applied");
            File.WriteAllBytes(path,bytes);
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var now=new DateTimeOffset(2026,12,8,10,0,0,TimeSpan.Zero);
            var closed=now-DsnCollectorSpool.MinimumReceiptRetention;
            var exact=DsnCollectorSpool.AssessReceiptRetention(directory,now,[new(id,closed)],true);
            Assert.Equal(new DsnReceiptRetentionAssessment(1,1,0,0,0,198),exact);
            var recent=DsnCollectorSpool.AssessReceiptRetention(directory,now,[new(id,closed.AddTicks(1))],true);
            Assert.Equal(new DsnReceiptRetentionAssessment(1,0,0,0,1,0),recent);
            Assert.Equal(bytes,File.ReadAllBytes(path));
            Assert.Equal(1,DsnCollectorSpool.Inspect(directory).AppliedReceipts);
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public async Task Applied_receipt_capacity_blocks_retained_attempts_but_not_legacy_delivery()
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-applied-");
        try
        {
            var path=dir.FullName;
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,clock);
            var packet=Packet(key,clock);
            var authenticated=verifier.Verify(packet);
            Assert.NotNull(authenticated);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("RYSTEM-DSN-RETAINED-1\0"u8);
            hash.AppendData(authenticated.Evidence.FeedbackToken.ToByteArray());
            hash.AppendData(authenticated.Wire.Span);
            var id="r"+Convert.ToHexString(hash.GetHashAndReset());
            var pending=Path.Combine(path,$"{id}.0.{clock.GetUtcNow().ToUnixTimeSeconds()}.pending");
            File.WriteAllBytes(pending,packet);
            File.SetUnixFileMode(pending,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            string WriteReceipt(string receiptId)
            {
                var body=System.Text.Encoding.ASCII.GetBytes($"1\n{receiptId}\n{new string('A',64)}\n");
                var bytes=System.Text.Encoding.ASCII.GetBytes(System.Text.Encoding.ASCII.GetString(body)+
                    Convert.ToHexString(SHA256.HashData(body))+"\n");
                var file=Path.Combine(path,receiptId+".applied");
                File.WriteAllBytes(file,bytes);
                if(OperatingSystem.IsLinux()) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                return file;
            }
            string last="";
            for(var i=0;i<DsnCollectorSpool.MaximumAppliedReceipts;i++)
                last=WriteReceipt("r"+i.ToString("X64",System.Globalization.CultureInfo.InvariantCulture));
            using(var spool=new DsnCollectorSpool(path,verifier,clock))
            {
                Assert.Equal(DsnSpoolCycleResult.Idle,await spool.RunOneAsync((_,_)=>throw new InvalidOperationException(),CancellationToken.None));
                Assert.Equal(packet,File.ReadAllBytes(pending));
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await spool.EnqueueAsync(Packet(key,clock),CancellationToken.None));
                Assert.Equal(DsnSpoolCycleResult.Applied,await spool.RunOneAsync((_,_)=>Task.FromResult(DsnDeliveryResult.Applied),CancellationToken.None));
                Assert.Equal(packet,File.ReadAllBytes(pending));
            }
            var overflow=WriteReceipt("r"+new string('F',64));
            Assert.Throws<InvalidOperationException>(()=>
            {
                if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
                using var spool=new DsnCollectorSpool(path,verifier,clock);
            });
            File.Delete(overflow); // Synthetic fixture cleanup only.
            File.Delete(last);
            using(var spool=new DsnCollectorSpool(path,verifier,clock))
                Assert.Equal(DsnSpoolCycleResult.Applied,await spool.RunOneAsync((bytes,_)=>
                {
                    Assert.Equal(packet,bytes.ToArray());
                    return Task.FromResult(DsnDeliveryResult.Applied);
                },CancellationToken.None));
            Assert.False(File.Exists(pending));
            Assert.Equal(DsnCollectorSpool.MaximumAppliedReceipts,Directory.GetFiles(path,"*.applied").Length);
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public async Task Attempts_are_bounded_and_quarantine_counts_against_capacity()
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-spool-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,clock);
            using var spool=new DsnCollectorSpool(dir.FullName,verifier,clock,capacity:1);
            var packet=Packet(key,clock);
            Assert.Equal(DsnSpoolEnqueueResult.Stored,await spool.EnqueueAsync(packet,CancellationToken.None));
            Assert.Equal(DsnSpoolEnqueueResult.Full,await spool.EnqueueAsync(Packet(key,clock),CancellationToken.None));
            var calls=0;
            Task<DsnDeliveryResult> Retry(ReadOnlyMemory<byte> bytes,CancellationToken ct)
            {
                Assert.Equal(packet,bytes.ToArray());
                calls++;
                return Task.FromResult(DsnDeliveryResult.Retry);
            }
            Assert.Equal(DsnSpoolCycleResult.Deferred,await spool.RunOneAsync(Retry,CancellationToken.None));
            clock.Advance(50);
            Assert.Equal(DsnSpoolCycleResult.Deferred,await spool.RunOneAsync(Retry,CancellationToken.None));
            clock.Advance(80);
            Assert.Equal(DsnSpoolCycleResult.Quarantined,await spool.RunOneAsync(Retry,CancellationToken.None));
            Assert.Equal(3,calls);
            Assert.Equal(packet,await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(dir.FullName,"*.quarantine"))));
            Assert.Equal(DsnSpoolCycleResult.Idle,await spool.RunOneAsync(Retry,CancellationToken.None));
            Assert.Equal(DsnSpoolEnqueueResult.Full,await spool.EnqueueAsync(Packet(key,clock),CancellationToken.None));
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public async Task Expired_or_rejected_frames_are_preserved_without_reattestation()
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-spool-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,clock);
            using var spool=new DsnCollectorSpool(dir.FullName,verifier,clock);
            var packet=Packet(key,clock);
            var forged=(byte[])packet.Clone();
            forged[^1]^=1;
            Assert.Equal(DsnSpoolEnqueueResult.Rejected,await spool.EnqueueAsync(forged,CancellationToken.None));
            Assert.Equal(DsnSpoolEnqueueResult.Stored,await spool.EnqueueAsync(packet,CancellationToken.None));
            clock.Advance(301);
            var calls=0;
            Assert.Equal(DsnSpoolCycleResult.Quarantined,await spool.RunOneAsync((_,_) =>
            {
                calls++;
                return Task.FromResult(DsnDeliveryResult.Applied);
            },CancellationToken.None));
            Assert.Equal(0,calls);
            Assert.Equal(DsnSpoolEnqueueResult.Rejected,await spool.EnqueueAsync(packet,CancellationToken.None));
            Assert.Equal(DsnSpoolEnqueueResult.Stored,await spool.EnqueueAsync(Packet(key,clock),CancellationToken.None));
            Assert.Equal(DsnSpoolCycleResult.Quarantined,await spool.RunOneAsync((_,_)=>Task.FromResult(DsnDeliveryResult.Rejected),CancellationToken.None));
            Assert.Equal(2,Directory.GetFiles(dir.FullName,"*.quarantine").Length);
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public async Task Cancellation_after_attempt_reserves_retry_and_partial_publish_is_quarantined_on_restart()
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-spool-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var clock=new Clock();
            var key=RandomNumberGenerator.GetBytes(32);
            using var verifier=new HmacRelayAttestationVerifier("postfix-lab",key,clock);
            using(var spool=new DsnCollectorSpool(dir.FullName,verifier,clock))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await spool.EnqueueAsync(Packet(key,clock),CancellationToken.None));
                using var cancellation=new CancellationTokenSource();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async ()=>
                {
                    if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
                    await spool.RunOneAsync((_,ct)=>
                    {
                        cancellation.Cancel();
                        ct.ThrowIfCancellationRequested();
                        return Task.FromResult(DsnDeliveryResult.Applied);
                    },cancellation.Token);
                });
            }
            var partial=Path.Combine(dir.FullName,$"{Guid.NewGuid():N}.0.{clock.GetUtcNow().ToUnixTimeSeconds()}.tmp");
            await File.WriteAllBytesAsync(partial,new byte[]{1,2});
            File.SetUnixFileMode(partial,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            using(var spool=new DsnCollectorSpool(dir.FullName,verifier,clock))
            {
                Assert.Empty(Directory.GetFiles(dir.FullName,"*.tmp"));
                Assert.Equal(new byte[]{1,2},await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(dir.FullName,"*.quarantine"))));
                Assert.Equal(DsnSpoolCycleResult.Idle,await spool.RunOneAsync((_,_)=>throw new InvalidOperationException(),CancellationToken.None));
                clock.Advance(50);
                Assert.Equal(DsnSpoolCycleResult.Applied,await spool.RunOneAsync((_,_)=>Task.FromResult(DsnDeliveryResult.Applied),CancellationToken.None));
            }
        }
        finally { dir.Delete(recursive:true); }
    }
}
