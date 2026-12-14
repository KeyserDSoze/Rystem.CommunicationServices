using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public enum DsnSpoolEnqueueResult { Stored, Rejected, Full, Duplicate }
public enum DsnSpoolCycleResult { Idle, Applied, Deferred, Quarantined }
public enum DsnReceiptArchiveResult { Stored, AlreadyArchived, Rejected, Conflict }
public enum DsnReceiptRetirementResult { Retired, AlreadyRetired, Rejected, Conflict, Full }

public sealed record DsnReceiptArchiveVerification(int Receipts,int ReceiptBytes,int ArchiveBytes)
{
    public override string ToString()=>"DsnReceiptArchiveVerification [redacted]";
}

public sealed record DsnReceiptRetentionCandidate(string Id,DateTimeOffset ClosedAt)
{
    public override string ToString()=>"DsnReceiptRetentionCandidate [redacted]";
}

public sealed record DsnReceiptRetentionAssessment(int Requested,int Eligible,int Unknown,int Uncertain,
    int TooRecent,long EligibleLogicalBytes)
{
    public override string ToString()=>"DsnReceiptRetentionAssessment [redacted]";
}

/// <summary>Structural offline inventory, not authenticated delivery status or disk quota.</summary>
[SupportedOSPlatform("linux")]
public sealed record DsnSpoolInventory(int PendingPackets,int AttemptedPendingPackets,
    int QuarantinedPackets,int TemporaryPackets,int RetainedPackets,int LegacyPackets,
    long PacketBytes,int AppliedReceipts,long AppliedReceiptBytes,int TemporaryReceipts,
    long TemporaryReceiptBytes,int CommittedReceiptOverlaps,int TemporaryReceiptOverlaps)
{
    public int RetiredReceipts {get;init;}
    public int RetiredRemaining=>DsnCollectorSpool.MaximumRetiredReceipts-RetiredReceipts;
    public long RetiredReceiptBytes=>(long)RetiredReceipts*198;
    public int OutstandingPackets=>RetainedPackets+LegacyPackets;
    public int OutstandingRemaining=>DsnCollectorSpool.MaximumEntries-OutstandingPackets;
    public int AppliedRemaining=>DsnCollectorSpool.MaximumAppliedReceipts-AppliedReceipts;
    public bool HasUncertainState=>QuarantinedPackets!=0 || TemporaryPackets!=0 ||
        TemporaryReceipts!=0 || CommittedReceiptOverlaps!=0;
    public override string ToString()=>"DsnSpoolInventory [redacted]";
}

/// <summary>Private collector-only spool for existing authenticated packets.
/// Never creates a new attestation or claims to verify original relay provenance.
/// One exclusive directory owner; the operator must protect ownership and ancestors.
/// Dispose only after all operations have completed.</summary>
[SupportedOSPlatform("linux")]
public sealed class DsnCollectorSpool : IDisposable
{
    public const int MaximumEntries=256;
    public const int MaximumAttempts=3;
    public const int MaximumAppliedReceipts=4096;
    public const int MaximumRetiredReceipts=16384;
    public const int MaximumRetentionBatch=16;
    public static readonly TimeSpan MinimumReceiptRetention=TimeSpan.FromDays(30);
    private const int AppliedReceiptBytes=198;
    // Eight-byte magic, UTC ticks, exact receipt and outer SHA-256.
    private const int ReceiptArchiveBytes=8+8+AppliedReceiptBytes+32;
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory=PrivateFile|UnixFileMode.UserExecute;
    private readonly string directory;
    private readonly IRelayAttestationVerifier verifier;
    private readonly TimeProvider clock;
    private readonly int capacity;
    private readonly FileStream ownership;
    private readonly SemaphoreSlim gate=new(1,1);
    private bool disposed;

    public DsnCollectorSpool(string directory,IRelayAttestationVerifier verifier,TimeProvider clock,int capacity=MaximumEntries)
    {
        if(!OperatingSystem.IsLinux()) throw new InvalidOperationException("DSN spool requires Linux.");
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(clock);
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || capacity is <1 or >MaximumEntries)
            throw new ArgumentException("Invalid private DSN spool configuration.");
        this.directory=Path.GetFullPath(directory);
        this.verifier=verifier;
        this.clock=clock;
        this.capacity=capacity;
        ownership=AcquireOwnership(this.directory);
        try
        {
            // A crash before publishing a packet leaves a temporary file. Preserve it for
            // review; it was never acknowledged as stored and must not be sent.
            foreach(var entry in Scan().Entries.Where(x=>x.State=="tmp")) Move(entry,entry with {State="quarantine"});
        }
        catch
        {
            ownership.Dispose();
            throw;
        }
    }

    public Task<DsnSpoolEnqueueResult> EnqueueAsync(ReadOnlyMemory<byte> packet,CancellationToken ct)=>
        EnqueueCoreAsync(packet,false,ct);

    // Only the retained-outcome path uses exact-report reservation identities.
    internal Task<DsnSpoolEnqueueResult> EnqueueRetainedAsync(ReadOnlyMemory<byte> packet,CancellationToken ct)=>
        EnqueueCoreAsync(packet,true,ct);

    private async Task<DsnSpoolEnqueueResult> EnqueueCoreAsync(ReadOnlyMemory<byte> packet,bool retained,CancellationToken ct)
    {
        if(packet.Length is <1 or >HmacRelayAttestationVerifier.MaximumPacketBytes) return DsnSpoolEnqueueResult.Rejected;
        await gate.WaitAsync(ct);
        byte[]? copy=null;
        try
        {
            EnsureOpen();
            copy=packet.ToArray();
            var authenticated=verifier.Verify(copy);
            if(authenticated is null) return DsnSpoolEnqueueResult.Rejected;
            var state=Scan();
            var id=retained?RetainedId(authenticated):Guid.NewGuid().ToString("N");
            // A reservation in ANY state blocks another publication, even if the
            // existing packet has expired or is incomplete. Never reset attempts.
            if(retained && (state.Applied.Contains(id) || state.Retired.Contains(id) || state.Entries.Any(x=>x.Id==id)))
                return DsnSpoolEnqueueResult.Duplicate;
            if(state.Entries.Count>=capacity || retained && state.Applied.Count>=MaximumAppliedReceipts)
                return DsnSpoolEnqueueResult.Full;
            var entry=new Entry(id,0,clock.GetUtcNow().ToUnixTimeSeconds(),"tmp");
            var temporary=PathFor(entry);
            using(var file=new FileStream(temporary,new FileStreamOptions
            {
                Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
                UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough
            }))
            {
                await file.WriteAsync(copy,ct);
                file.Flush(flushToDisk:true);
            }
            // Same-directory rename publishes only the complete flushed frame.
            // If interrupted beforehand, tmp remains retained and is never delivered.
            ct.ThrowIfCancellationRequested();
            Move(entry,entry with {State="pending"});
            return DsnSpoolEnqueueResult.Stored;
        }
        finally
        {
            if(copy is not null) CryptographicOperations.ZeroMemory(copy);
            gate.Release();
        }
    }

    public async Task<DsnSpoolCycleResult> RunOneAsync(
        Func<ReadOnlyMemory<byte>,CancellationToken,Task<DsnDeliveryResult>> deliver,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        await gate.WaitAsync(ct);
        byte[]? packet=null;
        try
        {
            EnsureOpen();
            var now=clock.GetUtcNow().ToUnixTimeSeconds();
            var state=Scan();
            // Never start a retained attempt without room for its acknowledgement.
            // Legacy random-ID packets do not consume receipt slots.
            var entry=state.Entries.Where(x=>x.State=="pending" && x.Due<=now &&
                (!x.Id.StartsWith('r') || state.Applied.Count<MaximumAppliedReceipts))
                .OrderBy(x=>x.Due).ThenBy(x=>x.Id,StringComparer.Ordinal).FirstOrDefault();
            if(entry is null) return DsnSpoolCycleResult.Idle;
            if(entry.Attempts>=MaximumAttempts) return Quarantine(entry);
            var path=PathFor(entry);
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                if(file.Length is >=1 and <=HmacRelayAttestationVerifier.MaximumPacketBytes)
                {
                    packet=new byte[(int)file.Length];
                    await file.ReadExactlyAsync(packet,ct);
                    if(file.ReadByte()!=-1) return Quarantine(entry);
                }
            }
            if(packet is null) return Quarantine(entry);
            var authenticated=verifier.Verify(packet);
            if(authenticated is null || entry.Id.StartsWith('r') && entry.Id!=RetainedId(authenticated))
                return Quarantine(entry);
            ct.ThrowIfCancellationRequested();
            // Count the attempt BEFORE any delivery. A crash/cancellation cannot reset the
            // counter or cause an immediate replay. Include the client's 35s maximum budget.
            var attempt=entry.Attempts+1;
            var next=entry with {Attempts=attempt,Due=now+(attempt==1?50:80)};
            Move(entry,next);
            DsnDeliveryResult result;
            try { result=await deliver(packet,ct); }
            catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
            catch(Exception) { result=DsnDeliveryResult.Unconfirmed; }
            if(result==DsnDeliveryResult.Applied)
            {
                if(next.Id.StartsWith('r')) PublishApplied(next,packet);
                File.Delete(PathFor(next));
                return DsnSpoolCycleResult.Applied;
            }
            if(result==DsnDeliveryResult.Rejected || attempt>=MaximumAttempts) return Quarantine(next);
            return DsnSpoolCycleResult.Deferred;
        }
        finally
        {
            if(packet is not null) CryptographicOperations.ZeroMemory(packet);
            gate.Release();
        }
    }

    private sealed record Entry(string Id,int Attempts,long Due,string State);

    // Token is fixed-width; report bytes are exact, not MIME-normalized. The
    // producer has already matched the independent outcome set to that report.
    // The full digest is private metadata, not a proof of provenance.
    private static string RetainedId(AuthenticatedRelayReport report)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("RYSTEM-DSN-RETAINED-1\0"u8);
        hash.AppendData(report.Evidence.FeedbackToken.ToByteArray());
        hash.AppendData(report.Wire.Span);
        return "r"+Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool ValidId(string id)=>
        id.Length==65 && id[0]=='r' && id.Skip(1).All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F') ||
        Guid.TryParseExact(id,"N",out var guid) && guid!=Guid.Empty && id==guid.ToString("N");

    private string PathFor(Entry entry)=>PathFor(directory,entry);

    private static string PathFor(string directory,Entry entry)=>Path.Combine(directory,string.Create(CultureInfo.InvariantCulture,
        $"{entry.Id}.{entry.Attempts}.{entry.Due}.{entry.State}"));

    private void Move(Entry from,Entry to)=>File.Move(PathFor(from),PathFor(to),overwrite:false);

    private DsnSpoolCycleResult Quarantine(Entry entry)
    {
        Move(entry,entry with {State="quarantine"});
        return DsnSpoolCycleResult.Quarantined;
    }

    private string AppliedPath(string id)=>AppliedPath(directory,id);

    private static string AppliedPath(string directory,string id)=>Path.Combine(directory,id+".applied");
    private static string RetiredPath(string directory,string id)=>Path.Combine(directory,id+".retired");

    private static bool UpperDigest(string value)=>value.Length==64 &&
        value.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static byte[] ReceiptBytes(string id,string packetDigest)
    {
        var body=Encoding.ASCII.GetBytes($"1\n{id}\n{packetDigest}\n");
        return Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(body)+
            Convert.ToHexString(SHA256.HashData(body))+"\n");
    }

    private void PublishApplied(Entry entry,byte[] packet)
    {
        var target=AppliedPath(entry.Id);
        var temporary=target+".tmp";
        var receipt=ReceiptBytes(entry.Id,Convert.ToHexString(SHA256.HashData(packet)));
        // A partial receipt or receipt/packet overlap is deliberately fail-stop.
        // Never silently infer acknowledgement or remove source on restart.
        using(var file=new FileStream(temporary,new FileStreamOptions
        {
            Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
            UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough
        }))
        {
            file.Write(receipt);
            file.Flush(flushToDisk:true);
        }
        File.Move(temporary,target,overwrite:false);
    }

    private static string ValidateApplied(string directory,string path,string id)
    {
        if(path!=AppliedPath(directory,id))
            throw new InvalidOperationException("Invalid applied receipt identity.");
        return ValidateReceiptFile(path,id);
    }

    private static string ValidateReceiptFile(string path,string id)
    {
        if(id.Length!=65 || !ValidId(id))
            throw new InvalidOperationException("Invalid receipt identity.");
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
        if(file.Length!=AppliedReceiptBytes)
            throw new InvalidOperationException("Invalid applied receipt length.");
        var bytes=new byte[AppliedReceiptBytes];
        file.ReadExactly(bytes);
        if(file.ReadByte()!=-1) throw new InvalidOperationException("Invalid applied receipt length.");
        return ValidateReceiptBytes(bytes,id);
    }

    private static string ValidateReceiptBytes(ReadOnlySpan<byte> bytes,string id)
    {
        if(id.Length!=65 || !ValidId(id) || bytes.Length!=AppliedReceiptBytes)
            throw new InvalidOperationException("Invalid applied receipt identity or length.");
        var fields=Encoding.ASCII.GetString(bytes).Split('\n');
        if(fields.Length!=5 || fields[0]!="1" || fields[1]!=id || !UpperDigest(fields[2]) ||
            !bytes.SequenceEqual(ReceiptBytes(id,fields[2])))
            throw new InvalidOperationException("Invalid applied receipt contents.");
        return fields[2];
    }

    /// <summary>Offline completion of a committed receipt publication. The operator
    /// must independently confirm Applied acknowledgement and trusted custody.
    /// No receipt promotion, delivery, re-attestation or inference from a digest.
    /// True means the exact residual packet was removed; false is a completed repeat.</summary>
    public static bool RecoverApplied(string directory,string id,bool acknowledgementConfirmed)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN spool requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            id is not {Length:65} || !ValidId(id) || !acknowledgementConfirmed)
            throw new ArgumentException("Explicit applied recovery configuration required.");
        directory=Path.GetFullPath(directory);
        using var owner=AcquireOwnership(directory);
        var state=Scan(directory,id);
        if(!state.Applied.Contains(id) || state.Entries.Any(x=>x.State=="tmp"))
            throw new InvalidOperationException("Missing committed receipt or uncertain publication.");
        var selected=state.Entries.SingleOrDefault(x=>x.Id==id);
        if(selected is null) return false;
        if(selected.State!="pending" || selected.Attempts==0)
            throw new InvalidOperationException("Expected attempted retained packet.");
        var receipt=AppliedPath(directory,id);
        CheckFile(receipt);
        var digest=ValidateApplied(directory,receipt,id);
        var path=PathFor(directory,selected);
        CheckFile(path);
        byte[]? packet=null;
        try
        {
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                if(file.Length is <1 or >HmacRelayAttestationVerifier.MaximumPacketBytes)
                    throw new InvalidOperationException("Invalid residual packet length.");
                packet=new byte[(int)file.Length];
                file.ReadExactly(packet);
                if(file.ReadByte()!=-1 || Convert.ToHexString(SHA256.HashData(packet))!=digest)
                    throw new InvalidOperationException("Residual packet does not match applied receipt.");
            }
            // Only the independently confirmed receipt and exact matching residual
            // are eligible. No access to key, report parser, socket or delivery.
            File.Delete(path);
            Scan(directory);
            return true;
        }
        finally { if(packet is not null) CryptographicOperations.ZeroMemory(packet); }
    }

    /// <summary>Read-only offline structural inspection under the same exclusive
    /// owner lock. May create the ordinary owner lock, never moves packet or receipt
    /// files. No authentication, freshness or acknowledgement inference.</summary>
    public static DsnSpoolInventory Inspect(string directory)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN spool requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Explicit private spool required.");
        directory=Path.GetFullPath(directory);
        using var owner=AcquireOwnership(directory);
        var temporaries=new Dictionary<string,long>(StringComparer.Ordinal);
        var state=Scan(directory,receiptTemporaries:temporaries);
        var retained=state.Entries.Count(x=>x.Id.StartsWith('r'));
        return new(state.Entries.Count(x=>x.State=="pending"),
            state.Entries.Count(x=>x.State=="pending" && x.Attempts!=0),
            state.Entries.Count(x=>x.State=="quarantine"),
            state.Entries.Count(x=>x.State=="tmp"),retained,state.Entries.Count-retained,
            state.Entries.Sum(x=>new FileInfo(PathFor(directory,x)).Length),
            state.Applied.Count,(long)state.Applied.Count*AppliedReceiptBytes,
            temporaries.Count,temporaries.Values.Sum(),
            state.Entries.Count(x=>state.Applied.Contains(x.Id)),
            temporaries.Keys.Count(id=>state.Applied.Contains(id) || state.Retired.Contains(id) || state.Entries.Any(x=>x.Id==id)))
        {RetiredReceipts=state.Retired.Count};
    }

    /// <summary>Read-only retention assessment. Closure and absence of holds
    /// must be independently established by the operator. File timestamps and
    /// receipt contents do not prove closure. No deletion or capacity release.</summary>
    public static DsnReceiptRetentionAssessment AssessReceiptRetention(string directory,DateTimeOffset now,
        IReadOnlyList<DsnReceiptRetentionCandidate> candidates,bool closureConfirmed)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN spool requires Linux.");
        ArgumentNullException.ThrowIfNull(candidates);
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            !closureConfirmed || now.Offset!=TimeSpan.Zero || now<=DateTimeOffset.UnixEpoch ||
            candidates.Count is <1 or >MaximumRetentionBatch)
            throw new ArgumentException("Explicit receipt retention configuration required.");
        var selected=candidates.Take(MaximumRetentionBatch+1).ToArray();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        if(selected.Length is <1 or >MaximumRetentionBatch)
            throw new ArgumentException("Invalid receipt retention selection.");
        foreach(var candidate in selected)
            if(candidate is null || candidate.Id is not {Length:65} || !ValidId(candidate.Id) ||
                candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
                candidate.ClosedAt>now || !ids.Add(candidate.Id))
                throw new ArgumentException("Invalid receipt retention selection.");
        directory=Path.GetFullPath(directory);
        using var owner=AcquireOwnership(directory);
        var temporaries=new Dictionary<string,long>(StringComparer.Ordinal);
        var state=Scan(directory,receiptTemporaries:temporaries);
        // Deliberately conservative: even an unrelated outstanding packet
        // prevents assessment of known committed receipts as eligible.
        var uncertain=state.Entries.Count!=0 || temporaries.Count!=0;
        var eligible=0; var unknown=0; var blocked=0; var recent=0;
        foreach(var candidate in selected)
        {
            if(!state.Applied.Contains(candidate.Id)) unknown++;
            else if(uncertain) blocked++;
            else if(now-candidate.ClosedAt<MinimumReceiptRetention) recent++;
            else eligible++;
        }
        return new(selected.Length,eligible,unknown,blocked,recent,(long)eligible*AppliedReceiptBytes);
    }

    /// <summary>Copy one independently closed receipt to protected archive custody.
    /// This does not release the source reservation or authorize its deletion.</summary>
    public static DsnReceiptArchiveResult ArchiveClosedReceipt(string directory,string archiveDirectory,
        DateTimeOffset now,DsnReceiptRetentionCandidate candidate,bool closureConfirmed)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN spool requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory) ||
            !closureConfirmed || now.Offset!=TimeSpan.Zero || now<=DateTimeOffset.UnixEpoch ||
            candidate is null || candidate.Id is not {Length:65} || !ValidId(candidate.Id) ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now)
            throw new ArgumentException("Explicit receipt archive configuration required.");
        directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        archiveDirectory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(directory==archiveDirectory || Nested(directory,archiveDirectory) || Nested(archiveDirectory,directory))
            throw new ArgumentException("Separate nonnested spool and archive required.");
        CheckDirectory(archiveDirectory);
        using var owner=AcquireOwnership(directory);
        var temporaries=new Dictionary<string,long>(StringComparer.Ordinal);
        var state=Scan(directory,receiptTemporaries:temporaries);
        if(!state.Applied.Contains(candidate.Id) || state.Entries.Count!=0 || temporaries.Count!=0 ||
            now-candidate.ClosedAt<MinimumReceiptRetention) return DsnReceiptArchiveResult.Rejected;

        var source=AppliedPath(directory,candidate.Id);
        CheckFile(source);
        var digest=ValidateApplied(directory,source,candidate.Id);
        // ReceiptBytes reconstructs the exact bytes just validated by the strict parser.
        var receipt=ReceiptBytes(candidate.Id,digest);
        var bytes=new byte[ReceiptArchiveBytes];
        "RDSNARC1"u8.CopyTo(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8,8),candidate.ClosedAt.UtcDateTime.Ticks);
        receipt.CopyTo(bytes,16);
        SHA256.HashData(bytes.AsSpan(0,ReceiptArchiveBytes-32),bytes.AsSpan(ReceiptArchiveBytes-32));
        var target=Path.Combine(archiveDirectory,candidate.Id+".archive");
        var temporary=target+".tmp";
        CheckDirectory(archiveDirectory);
        if(PathExists(temporary)) throw new InvalidOperationException("Incomplete receipt archive publication.");
        if(PathExists(target))
        {
            CheckFile(target);
            using var existing=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.None);
            if(existing.Length!=ReceiptArchiveBytes) return DsnReceiptArchiveResult.Conflict;
            var actual=new byte[ReceiptArchiveBytes];
            existing.ReadExactly(actual);
            return existing.ReadByte()==-1 && actual.AsSpan().SequenceEqual(bytes)?
                DsnReceiptArchiveResult.AlreadyArchived:DsnReceiptArchiveResult.Conflict;
        }
        using(var file=new FileStream(temporary,new FileStreamOptions
        {
            Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
            UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough
        }))
        {
            file.Write(bytes);
            file.Flush(flushToDisk:true);
        }
        File.Move(temporary,target,overwrite:false);
        return DsnReceiptArchiveResult.Stored;
    }

    /// <summary>Verify the selected archive independently of its source spool.
    /// This establishes structural integrity, not closure, custody or acknowledgement.</summary>
    public static DsnReceiptArchiveVerification VerifyReceiptArchive(string archiveDirectory,string id)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN spool requires Linux.");
        if(string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory) ||
            id is not {Length:65} || !ValidId(id))
            throw new ArgumentException("Explicit receipt archive selection required.");
        archiveDirectory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        CheckDirectory(archiveDirectory);
        var bytes=ReadVerifiedArchive(archiveDirectory,id);
        try { return new(1,AppliedReceiptBytes,ReceiptArchiveBytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] ReadVerifiedArchive(string archiveDirectory,string id)
    {
        CheckDirectory(archiveDirectory);
        var target=Path.Combine(archiveDirectory,id+".archive");
        if(PathExists(target+".tmp")) throw new InvalidOperationException("Incomplete receipt archive publication.");
        CheckFile(target);
        var bytes=new byte[ReceiptArchiveBytes];
        try
        {
            using(var file=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                if(file.Length!=ReceiptArchiveBytes) throw new InvalidOperationException("Invalid receipt archive length.");
                file.ReadExactly(bytes);
                if(file.ReadByte()!=-1) throw new InvalidOperationException("Invalid receipt archive length.");
            }
            ValidateArchiveBytes(bytes,id);
            // Do not report a concurrently interrupted selected publication as verified.
            if(PathExists(target+".tmp")) throw new InvalidOperationException("Incomplete receipt archive publication.");
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    /// <summary>Retire one independently closed receipt only after independently
    /// confirmed archive custody. Preserve exact receipt as a permanent duplicate
    /// reservation in a separate bounded class. No automatic expiry or reuse.</summary>
    public static DsnReceiptRetirementResult RetireArchivedReceipt(string directory,string archiveDirectory,
        DateTimeOffset now,DsnReceiptRetentionCandidate candidate,bool archiveCustodyConfirmed)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN spool requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory) ||
            !archiveCustodyConfirmed || now.Offset!=TimeSpan.Zero || now<=DateTimeOffset.UnixEpoch ||
            candidate is null || candidate.Id is not {Length:65} || !ValidId(candidate.Id) ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now)
            throw new ArgumentException("Explicit receipt retirement configuration required.");
        directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        archiveDirectory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(directory==archiveDirectory || Nested(directory,archiveDirectory) || Nested(archiveDirectory,directory))
            throw new ArgumentException("Separate nonnested spool and archive required.");
        CheckDirectory(archiveDirectory);
        using var owner=AcquireOwnership(directory);
        var temporaries=new Dictionary<string,long>(StringComparer.Ordinal);
        var state=Scan(directory,receiptTemporaries:temporaries);
        if(state.Entries.Count!=0 || temporaries.Count!=0 ||
            now-candidate.ClosedAt<MinimumReceiptRetention) return DsnReceiptRetirementResult.Rejected;
        var already=state.Retired.Contains(candidate.Id);
        if(!already && !state.Applied.Contains(candidate.Id)) return DsnReceiptRetirementResult.Rejected;
        if(!already && state.Retired.Count>=MaximumRetiredReceipts) return DsnReceiptRetirementResult.Full;

        var bytes=ReadVerifiedArchive(archiveDirectory,candidate.Id);
        try
        {
            var retired=RetiredPath(directory,candidate.Id);
            var source=already?retired:AppliedPath(directory,candidate.Id);
            CheckFile(source);
            var digest=ValidateReceiptFile(source,candidate.Id);
            if(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8,8))!=candidate.ClosedAt.UtcDateTime.Ticks ||
                !bytes.AsSpan(16,AppliedReceiptBytes).SequenceEqual(ReceiptBytes(candidate.Id,digest)))
                return DsnReceiptRetirementResult.Conflict;
            if(already) return DsnReceiptRetirementResult.AlreadyRetired;
            // Atomic rename preserves the identity and exact receipt bytes, with
            // no deletion window or separate reservation publication.
            File.Move(source,retired,overwrite:false);
            Scan(directory);
            return DsnReceiptRetirementResult.Retired;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void ValidateArchiveBytes(ReadOnlySpan<byte> bytes,string id)
    {
        if(bytes.Length!=ReceiptArchiveBytes || !bytes[..8].SequenceEqual("RDSNARC1"u8))
            throw new InvalidOperationException("Invalid receipt archive format.");
        Span<byte> checksum=stackalloc byte[32];
        SHA256.HashData(bytes[..^32],checksum);
        if(!CryptographicOperations.FixedTimeEquals(checksum,bytes[^32..]))
            throw new InvalidOperationException("Invalid receipt archive checksum.");
        var ticks=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(8,8));
        if(ticks<=DateTimeOffset.UnixEpoch.Ticks || ticks>DateTimeOffset.MaxValue.Ticks)
            throw new InvalidOperationException("Invalid archived closure time.");
        ValidateReceiptBytes(bytes.Slice(16,AppliedReceiptBytes),id);
    }

    private static bool Nested(string parent,string child)=>
        child.StartsWith(Path.EndsInDirectorySeparator(parent)?parent:parent+Path.DirectorySeparatorChar,StringComparison.Ordinal);

    private static bool PathExists(string path)=>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private (List<Entry> Entries,HashSet<string> Applied,HashSet<string> Retired) Scan()=>Scan(directory);

    private static (List<Entry> Entries,HashSet<string> Applied,HashSet<string> Retired) Scan(string directory,string? recoveringId=null,
        Dictionary<string,long>? receiptTemporaries=null)
    {
        CheckDirectory(directory);
        var entries=new List<Entry>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        var applied=new HashSet<string>(StringComparer.Ordinal);
        var retired=new HashSet<string>(StringComparer.Ordinal);
        foreach(var path in Directory.EnumerateFileSystemEntries(directory))
        {
            if(Path.GetFileName(path)==".collector.lock") continue;
            CheckFile(path);
            var parts=Path.GetFileName(path).Split('.');
            // Only offline inventory may describe incomplete receipt publications.
            // Treat their bytes as uncertain, never as committed receipts.
            if(receiptTemporaries is not null && parts.Length==3 && parts[1]=="applied" && parts[2]=="tmp")
            {
                var id=parts[0];
                var length=new FileInfo(path).Length;
                if(id.Length!=65 || !ValidId(id) || path!=AppliedPath(directory,id)+".tmp" ||
                    length>AppliedReceiptBytes || receiptTemporaries.Count>=MaximumAppliedReceipts ||
                    !receiptTemporaries.TryAdd(id,length))
                    throw new InvalidOperationException("Invalid temporary applied receipt.");
                continue;
            }
            if(parts.Length==2 && parts[1]=="retired")
            {
                if(retired.Count>=MaximumRetiredReceipts || !retired.Add(parts[0]) ||
                    path!=RetiredPath(directory,parts[0]))
                    throw new InvalidOperationException("Retired receipt capacity or identity conflict.");
                ValidateReceiptFile(path,parts[0]);
                continue;
            }
            if(parts.Length==2 && parts[1]=="applied")
            {
                if(applied.Count>=MaximumAppliedReceipts || !applied.Add(parts[0]))
                    throw new InvalidOperationException("Applied receipt capacity or identity conflict.");
                ValidateApplied(directory,path,parts[0]);
                continue;
            }
            if(entries.Count>=MaximumEntries) throw new InvalidOperationException("Private DSN spool exceeds its supported capacity.");
            if(parts.Length!=4 || !ValidId(parts[0]) ||
                !int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var attempts) || attempts is <0 or >MaximumAttempts ||
                !long.TryParse(parts[2],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var due) ||
                parts[3] is not ("tmp" or "pending" or "quarantine") || !ids.Add(parts[0]))
                throw new InvalidOperationException("Unexpected entry in private DSN spool.");
            var entry=new Entry(parts[0],attempts,due,parts[3]);
            if(!string.Equals(path,PathFor(directory,entry),StringComparison.Ordinal) || parts[3]=="tmp" && attempts!=0)
                throw new InvalidOperationException("Noncanonical entry in private DSN spool.");
            entries.Add(entry);
        }
        if(applied.Overlaps(retired) || entries.Any(x=>retired.Contains(x.Id)))
            throw new InvalidOperationException("Retired receipt identity conflict.");
        if(receiptTemporaries is null && entries.Any(x=>applied.Contains(x.Id) && x.Id!=recoveringId))
            throw new InvalidOperationException("Applied receipt overlaps a retained packet.");
        return (entries,applied,retired);
    }

    private static FileStream AcquireOwnership(string directory)
    {
        CheckDirectory(directory);
        var lockPath=Path.Combine(directory,".collector.lock");
        if(new FileInfo(lockPath).LinkTarget is not null) throw new InvalidOperationException("Invalid private DSN spool lock.");
        var owner=new FileStream(lockPath,new FileStreamOptions
        {
            Mode=FileMode.OpenOrCreate,Access=FileAccess.ReadWrite,Share=FileShare.None,UnixCreateMode=PrivateFile
        });
        try
        {
            CheckFile(lockPath);
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    private static void CheckDirectory(string directory)
    {
        var folder=new DirectoryInfo(directory);
        if(!folder.Exists || folder.LinkTarget is not null || File.GetUnixFileMode(directory)!=PrivateDirectory)
            throw new InvalidOperationException("DSN spool requires a private non-symlink directory (0700).");
    }

    private static void CheckFile(string path)
    {
        var file=new FileInfo(path);
        if(!file.Exists || file.LinkTarget is not null || File.GetUnixFileMode(path)!=PrivateFile)
            throw new InvalidOperationException("Unexpected file in private DSN spool.");
    }

    private void EnsureOpen()=>ObjectDisposedException.ThrowIf(disposed,this);

    public void Dispose()
    {
        if(disposed) return;
        disposed=true;
        ownership.Dispose();
        gate.Dispose();
    }

    public override string ToString()=>"DsnCollectorSpool [redacted]";
}
