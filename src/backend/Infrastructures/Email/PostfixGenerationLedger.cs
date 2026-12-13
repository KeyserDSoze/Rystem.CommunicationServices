using Rystem.CommunicationServices.Business.Email;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public enum PostfixGenerationRegistration { Stored, AlreadyRegistered, Rejected, Conflict, Full }
public enum PostfixArchiveResult { Stored, AlreadyArchived, Rejected, Conflict }
public enum PostfixArchiveSealResult { Stored, AlreadySealed, Rejected, Conflict }
public enum PostfixArchiveReservationResult { Stored, AlreadyReserved, Rejected, Conflict }
public enum PostfixArchiveRetirementResult { Retired, AlreadyRetired, Rejected, Conflict, Full }

public sealed record PostfixArchiveVerification(int OriginalBindings,int OutcomeSnapshots,long CommittedBytes)
{
    public override string ToString()=>"PostfixArchiveVerification [redacted]";
}

public readonly record struct PostfixIncompletePublication(Guid Generation,PostfixOutcomeLog? Kind=null,int Slot=0)
{
    public override string ToString()=>"PostfixIncompletePublication [redacted]";
}

public sealed record PostfixLedgerUncertainFile(PostfixIncompletePublication Publication,bool Held,long Bytes)
{
    public override string ToString()=>"PostfixLedgerUncertainFile [redacted]";
}

public sealed record PostfixLedgerInventory(int OriginalBindings,int LegacyBindings,int OutcomeSnapshots,
    long CommittedBytes,IReadOnlyList<PostfixLedgerUncertainFile> UncertainFiles)
{
    public int SealedGenerations { get; init; }
    public int ReservedGenerations { get; init; }
    public int RetiredGenerations { get; init; }
    public int HeldFiles=>UncertainFiles.Count(x=>x.Held);
    public int TemporaryFiles=>UncertainFiles.Count(x=>!x.Held);
    public long UncertainBytes=>UncertainFiles.Sum(x=>x.Bytes);
    public override string ToString()=>"PostfixLedgerInventory [redacted]";
}

// ClosedAt is an independently verified operator input, not a ledger-derived fact.
public readonly record struct PostfixRetentionCandidate(Guid Generation,DateTimeOffset ClosedAt)
{
    public override string ToString()=>"PostfixRetentionCandidate [redacted]";
}

public sealed record PostfixRetentionAssessment(int Requested,int Eligible,int Unknown,int Legacy,
    int Uncertain,int TooRecent,long EligibleLogicalBytes)
{
    public override string ToString()=>"PostfixRetentionAssessment [redacted]";
}

/// <summary>Private immutable consistency ledger, not proof of source provenance.
/// The caller independently verifies the original submission before registration.
/// Operator controls the directory, ancestors, ownership and file replacement.
/// No automatic deletion, queue reuse, recovery, signing or source acquisition.</summary>
public sealed class PostfixGenerationLedger : IDisposable
{
    public const int MaximumEntries=256;
    public const int MaximumOutcomesPerKind=3;
    public const int MaximumRecoveryBatch=16;
    public const int MaximumRetiredGenerations=4096;
    private const int MaximumTombstoneBytes=2*256+65;
    public static readonly TimeSpan MinimumRetention=TimeSpan.FromDays(30);
    private const int MaximumEnvelopeBytes=65536;
    private const int MaximumHeaderBytes=256;
    private const int MaximumArchiveBytes=52+(1+2*MaximumOutcomesPerKind)*(8+64+MaximumHeaderBytes+MaximumEnvelopeBytes)+32;
    private const int MaximumHeldFiles=MaximumEntries*(1+2*MaximumOutcomesPerKind);
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    private readonly string directory;
    private readonly int capacity;
    private readonly PostfixSnapshotEvidence parser;
    private readonly FileStream ownership;
    private readonly object gate=new();
    private bool disposed;

    public PostfixGenerationLedger(string directory,string returnPath,int capacity=MaximumEntries):
        this(directory,returnPath,capacity,null) { }

    // Only explicit offline recovery or inventory may exclude validated temporary files.
    // The exclusive owner is acquired before validation and held through the rename.
    private PostfixGenerationLedger(string directory,string returnPath,int capacity,IReadOnlySet<string>? selectedTemporaries,InventoryBuilder? inventory=null,RetirementRecovery? recovery=null)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix ledger requires Linux.");
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || capacity is <1 or >MaximumEntries)
            throw new ArgumentException("Invalid private generation ledger configuration.");
        this.directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        this.capacity=capacity;
        parser=new(returnPath);
        CheckDirectory();
        var path=Path.Combine(this.directory,".generation.lock");
        if(new FileInfo(path).LinkTarget is not null) throw new InvalidOperationException("Invalid ledger lock.");
        ownership=new FileStream(path,new FileStreamOptions
        {
            Mode=FileMode.OpenOrCreate,Access=FileAccess.ReadWrite,Share=FileShare.None,UnixCreateMode=PrivateFile
        });
        try
        {
            CheckFile(path);
            ReadAll(selectedTemporaries,inventory,recovery:recovery);
        }
        catch { ownership.Dispose(); throw; }
    }

    /// <summary>Explicit operator recovery, never a normal startup action.
    /// Hold only one selected interrupted publication; validate all other state.
    /// Does not infer provenance, complete an interrupted write, delete bytes or
    /// authorize another capture for the held target. Stop all ledger owners first.
    /// A null kind selects the original binding; otherwise select the exact slot.</summary>
    public static bool HoldIncomplete(string directory,string returnPath,Guid generation,
        PostfixOutcomeLog? kind=null,int slot=0)
    {
        var name=PublicationName(new(generation,kind,slot));
        using var ledger=new PostfixGenerationLedger(directory,returnPath,MaximumEntries,
            new HashSet<string>(StringComparer.Ordinal){name+".tmp"});
        var target=Path.Combine(ledger.directory,name);
        var temporary=target+".tmp";
        if(!File.Exists(temporary)) return false;
        CheckHeldFile(temporary);
        // Same directory, no replacement, no parsing or promotion of uncertain bytes.
        File.Move(temporary,target+".held",overwrite:false);
        ledger.ReadAll();
        return true;
    }

    /// <summary>Explicit bounded offline batch. All committed state and all selected
    /// sources/destinations are checked before moving any file. Already-held selections
    /// are accepted for retry; missing selections and unselected partials fail closed.
    /// Each rename is independent: an I/O failure can leave partial progress. Retry
    /// the identical batch after investigating the failure. No promotion or deletion.</summary>
    public static int HoldIncompleteBatch(string directory,string returnPath,
        IReadOnlyList<PostfixIncompletePublication> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);
        var count=selections.Count;
        if(count is <1 or >MaximumRecoveryBatch)
            throw new ArgumentException("Invalid incomplete publication batch size.");
        var names=new HashSet<string>(StringComparer.Ordinal);
        for(var i=0;i<count;i++)
            if(!names.Add(PublicationName(selections[i])+".tmp"))
                throw new ArgumentException("Duplicate incomplete publication selection.");
        using var ledger=new PostfixGenerationLedger(directory,returnPath,MaximumEntries,names);
        var moves=new List<(string Source,string Destination)>();
        foreach(var name in names.OrderBy(x=>x,StringComparer.Ordinal))
        {
            var source=Path.Combine(ledger.directory,name);
            var destination=source[..^4]+".held";
            var temporary=File.Exists(source);
            var held=File.Exists(destination);
            if(temporary==held)
                throw new InvalidOperationException("Missing or conflicting incomplete publication selection.");
            if(held)
            {
                CheckHeldFile(destination);
                continue;
            }
            CheckHeldFile(source);
            moves.Add((source,destination));
        }
        foreach(var move in moves)
            File.Move(move.Source,move.Destination,overwrite:false);
        ledger.ReadAll();
        return moves.Count;
    }

    /// <summary>Offline administrative inventory under the same exclusive owner lock.
    /// Validate committed evidence; list canonical private temporary/held files without
    /// interpreting their contents. No evidence mutation, promotion, deletion or
    /// source trust inference. Generation selectors are private administrative data.
    /// Stop other owners first; the ordinary lock file may be created.</summary>
    public static PostfixLedgerInventory Inspect(string directory,string returnPath)
    {
        var inventory=new InventoryBuilder();
        using var ledger=new PostfixGenerationLedger(directory,returnPath,MaximumEntries,null,inventory);
        return inventory.Build();
    }

    /// <summary>Dry-run only. Caller must independently verify closure of the entire
    /// generation, no remaining delivery/feedback work and applicable legal holds.
    /// No timestamp is inferred from filenames, file times, reports or outcome slots.
    /// Never authorizes deletion, retirement or reuse; no evidence bytes returned.</summary>
    public static PostfixRetentionAssessment AssessRetention(string directory,string returnPath,
        DateTimeOffset now,IReadOnlyList<PostfixRetentionCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if(now.Offset!=TimeSpan.Zero || candidates.Count is <1 or >MaximumRecoveryBatch)
            throw new ArgumentException("Invalid retention assessment configuration.");
        var selected=new Dictionary<Guid,DateTimeOffset>();
        for(var i=0;i<candidates.Count;i++)
        {
            var candidate=candidates[i];
            if(candidate.Generation==Guid.Empty || candidate.ClosedAt.Offset!=TimeSpan.Zero ||
                candidate.ClosedAt<=DateTimeOffset.UnixEpoch || candidate.ClosedAt>now ||
                !selected.TryAdd(candidate.Generation,candidate.ClosedAt))
                throw new ArgumentException("Invalid retention candidate.");
        }
        var inventory=new InventoryBuilder();
        using var ledger=new PostfixGenerationLedger(directory,returnPath,MaximumEntries,null,inventory);
        var summary=inventory.Build();
        int eligible=0,unknown=0,legacy=0,uncertain=0,tooRecent=0;
        long bytes=0;
        foreach(var candidate in selected)
        {
            if(!inventory.Generations.TryGetValue(candidate.Key,out var generation)) { unknown++; continue; }
            if(generation.Legacy) { legacy++; continue; }
            // Uncertain records may contain an unknown identity/token. Conservatively
            // block all known current generations until all uncertainty is resolved.
            if(summary.UncertainFiles.Count!=0) { uncertain++; continue; }
            if(now-candidate.Value<MinimumRetention) { tooRecent++; continue; }
            eligible++;
            bytes+=generation.Bytes;
        }
        return new(selected.Count,eligible,unknown,legacy,uncertain,tooRecent,bytes);
    }

    /// <summary>Copy one explicitly closed eligible generation to a private archive.
    /// No source deletion, retirement or reuse. The operator verifies closure and
    /// applicable holds independently and protects both directories and ancestors.
    /// The archive is a deterministic consistency copy, not a proof of provenance.</summary>
    public static PostfixArchiveResult ArchiveClosedGeneration(string directory,string returnPath,
        string archiveDirectory,DateTimeOffset now,PostfixRetentionCandidate candidate)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix archive requires Linux.");
        if(now.Offset!=TimeSpan.Zero || candidate.Generation==Guid.Empty ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory))
            throw new ArgumentException("Invalid archive configuration.");
        var source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var archive=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(source==archive || IsWithin(source,archive) || IsWithin(archive,source))
            throw new ArgumentException("Separate non-nested archive directory required.");
        var info=new DirectoryInfo(archive);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(archive)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Private archive directory required.");
        var inventory=new InventoryBuilder();
        using var ledger=new PostfixGenerationLedger(source,returnPath,MaximumEntries,null,inventory);
        if(!inventory.Generations.TryGetValue(candidate.Generation,out var generation) ||
            generation.Legacy || inventory.Build().UncertainFiles.Count!=0 ||
            now-candidate.ClosedAt<MinimumRetention) return PostfixArchiveResult.Rejected;
        var target=Path.Combine(archive,candidate.Generation.ToString("N")+".archive");
        var temporary=target+".tmp";
        RejectPartialArchive(temporary);
        var contents=BuildArchive(source,candidate,generation.Bytes);
        try
        {
            if(File.Exists(target) || Directory.Exists(target) || new FileInfo(target).LinkTarget is not null)
                return ArchiveEquals(target,contents)?PostfixArchiveResult.AlreadyArchived:PostfixArchiveResult.Conflict;
            PublishFile(target,Array.Empty<byte>(),contents);
            return PostfixArchiveResult.Stored;
        }
        finally { CryptographicOperations.ZeroMemory(contents); }
    }

    /// <summary>Explicitly seal an eligible generation after exact archive comparison.
    /// No source bytes removed. Receipt binds the entire archive and asserted closure,
    /// not its location or durable availability. Trusted private operator custody required.</summary>
    public static PostfixArchiveSealResult SealArchivedGeneration(string directory,string returnPath,
        string archiveDirectory,DateTimeOffset now,PostfixRetentionCandidate candidate)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix archive requires Linux.");
        if(now.Offset!=TimeSpan.Zero || candidate.Generation==Guid.Empty ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory))
            throw new ArgumentException("Invalid archive seal configuration.");
        var source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var archive=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(source==archive || IsWithin(source,archive) || IsWithin(archive,source))
            throw new ArgumentException("Separate non-nested archive directory required.");
        var info=new DirectoryInfo(archive);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(archive)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Private archive directory required.");
        var inventory=new InventoryBuilder();
        using var ledger=new PostfixGenerationLedger(source,returnPath,MaximumEntries,null,inventory);
        if(!inventory.Generations.TryGetValue(candidate.Generation,out var generation) ||
            generation.Legacy || inventory.Build().UncertainFiles.Count!=0 ||
            now-candidate.ClosedAt<MinimumRetention) return PostfixArchiveSealResult.Rejected;
        var target=Path.Combine(archive,candidate.Generation.ToString("N")+".archive");
        RejectPartialArchive(target+".tmp");
        var contents=BuildArchive(source,candidate,generation.Bytes);
        try
        {
            if(!ArchiveEquals(target,contents)) return PostfixArchiveSealResult.Conflict;
            var receipt=Encoding.ASCII.GetBytes(ReceiptText(candidate,Convert.ToHexString(SHA256.HashData(contents))));
            var path=ledger.ReceiptPath(candidate.Generation);
            if(File.Exists(path))
            {
                var existing=ReadBoundedFile(path,MaximumHeaderBytes);
                try { return existing.AsSpan().SequenceEqual(receipt)?
                    PostfixArchiveSealResult.AlreadySealed:PostfixArchiveSealResult.Conflict; }
                finally { CryptographicOperations.ZeroMemory(existing); }
            }
            PublishFile(path,receipt,Array.Empty<byte>());
            ledger.ReadAll();
            return PostfixArchiveSealResult.Stored;
        }
        finally { CryptographicOperations.ZeroMemory(contents); }
    }

    /// <summary>Reserve an already sealed identity before any future retirement.
    /// Requires exact archive equality under the source owner lock. No source deletion,
    /// retirement, source identity reuse or authorization to reclaim capacity.</summary>
    public static PostfixArchiveReservationResult ReserveArchivedIdentity(string directory,string returnPath,
        string archiveDirectory,DateTimeOffset now,PostfixRetentionCandidate candidate)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix archive requires Linux.");
        if(now.Offset!=TimeSpan.Zero || candidate.Generation==Guid.Empty ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory))
            throw new ArgumentException("Invalid archive reservation configuration.");
        var source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var archive=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(source==archive || IsWithin(source,archive) || IsWithin(archive,source))
            throw new ArgumentException("Separate non-nested archive directory required.");
        var info=new DirectoryInfo(archive);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(archive)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Private archive directory required.");
        var inventory=new InventoryBuilder();
        using var ledger=new PostfixGenerationLedger(source,returnPath,MaximumEntries,null,inventory);
        if(!inventory.Generations.TryGetValue(candidate.Generation,out var generation) ||
            generation.Legacy || inventory.Build().UncertainFiles.Count!=0 ||
            now-candidate.ClosedAt<MinimumRetention || !File.Exists(ledger.ReceiptPath(candidate.Generation)))
            return PostfixArchiveReservationResult.Rejected;
        var target=Path.Combine(archive,candidate.Generation.ToString("N")+".archive");
        RejectPartialArchive(target+".tmp");
        var contents=BuildArchive(source,candidate,generation.Bytes);
        try
        {
            if(!ArchiveEquals(target,contents)) return PostfixArchiveReservationResult.Conflict;
            var digest=Convert.ToHexString(SHA256.HashData(contents));
            var receipt=ReadBoundedFile(ledger.ReceiptPath(candidate.Generation),MaximumHeaderBytes);
            try
            {
                if(!receipt.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(ReceiptText(candidate,digest))))
                    return PostfixArchiveReservationResult.Conflict;
                var binding=ledger.ReadBinding(Path.Combine(source,$"{candidate.Generation:N}.binding"),out var envelope);
                try
                {
                    if(envelope is null) throw new InvalidOperationException("Reservation requires retained original.");
                }
                finally { if(envelope is not null) CryptographicOperations.ZeroMemory(envelope); }
                var reservation=ReservationBytes(binding,receipt);
                try
                {
                    var path=ledger.ReservationPath(candidate.Generation);
                    if(File.Exists(path))
                    {
                        var existing=ReadBoundedFile(path,2*MaximumHeaderBytes);
                        try { return existing.AsSpan().SequenceEqual(reservation)?
                            PostfixArchiveReservationResult.AlreadyReserved:PostfixArchiveReservationResult.Conflict; }
                        finally { CryptographicOperations.ZeroMemory(existing); }
                    }
                    PublishFile(path,reservation,Array.Empty<byte>());
                    ledger.ReadAll();
                    return PostfixArchiveReservationResult.Stored;
                }
                finally { CryptographicOperations.ZeroMemory(reservation); }
            }
            finally { CryptographicOperations.ZeroMemory(receipt); }
        }
        finally { CryptographicOperations.ZeroMemory(contents); }
    }

    /// <summary>Explicit offline retirement after independently verified closure and
    /// durable archive custody. Revalidate exact archive and source, then persist a
    /// fail-stop marker before removing only the selected live generation files.
    /// No automatic recovery: an interrupted transition blocks normal startup.
    /// Operator must protect both directories and ancestors and ensure backup custody.
    /// No power-loss durability or legal-hold proof.</summary>
    public static PostfixArchiveRetirementResult RetireArchivedGeneration(string directory,string returnPath,
        string archiveDirectory,DateTimeOffset now,PostfixRetentionCandidate candidate,bool archiveCustodyConfirmed)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix archive requires Linux.");
        if(now.Offset!=TimeSpan.Zero || candidate.Generation==Guid.Empty ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory))
            throw new ArgumentException("Invalid archive retirement configuration.");
        if(!archiveCustodyConfirmed) return PostfixArchiveRetirementResult.Rejected;
        var source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var archive=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(source==archive || IsWithin(source,archive) || IsWithin(archive,source))
            throw new ArgumentException("Separate non-nested archive directory required.");
        var info=new DirectoryInfo(archive);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(archive)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Private archive directory required.");
        var inventory=new InventoryBuilder();
        using var ledger=new PostfixGenerationLedger(source,returnPath,MaximumEntries,null,inventory);
        if(inventory.Build().UncertainFiles.Count!=0 || now-candidate.ClosedAt<MinimumRetention)
            return PostfixArchiveRetirementResult.Rejected;
        var name=candidate.Generation.ToString("N");
        var target=Path.Combine(archive,name+".archive");
        var retired=ledger.RetiredPath(candidate.Generation);
        RejectPartialArchive(target+".tmp");
        if(File.Exists(retired))
        {
            var tombstone=ledger.ReadTombstone(retired);
            if(tombstone.Candidate!=candidate) return PostfixArchiveRetirementResult.Conflict;
            // An exact repeat must still demonstrate the independently retained archive.
            VerifyArchive(archive,returnPath,candidate.Generation);
            var retained=ReadBoundedFile(target,MaximumArchiveBytes);
            try { return Convert.ToHexString(SHA256.HashData(retained))==tombstone.ArchiveDigest?
                PostfixArchiveRetirementResult.AlreadyRetired:PostfixArchiveRetirementResult.Conflict; }
            finally { CryptographicOperations.ZeroMemory(retained); }
        }
        if(!inventory.Generations.TryGetValue(candidate.Generation,out var generation) ||
            generation.Legacy || !File.Exists(ledger.ReservationPath(candidate.Generation)) ||
            !File.Exists(ledger.ReceiptPath(candidate.Generation)))
            return PostfixArchiveRetirementResult.Rejected;
        if(inventory.RetiredGenerations>=MaximumRetiredGenerations) return PostfixArchiveRetirementResult.Full;
        var contents=BuildArchive(source,candidate,generation.Bytes);
        try
        {
            if(!ArchiveEquals(target,contents)) return PostfixArchiveRetirementResult.Conflict;
            var digest=Convert.ToHexString(SHA256.HashData(contents));
            var receipt=ReadBoundedFile(ledger.ReceiptPath(candidate.Generation),MaximumHeaderBytes);
            try
            {
                if(!receipt.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(ReceiptText(candidate,digest))))
                    return PostfixArchiveRetirementResult.Conflict;
                var reservation=ReadBoundedFile(ledger.ReservationPath(candidate.Generation),2*MaximumHeaderBytes);
                try
                {
                    var marker=Path.Combine(source,name+".retiring");
                    var checksum=Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(reservation))+"\n");
                    PublishFile(marker,reservation,checksum);
                    // From this point any interruption leaves a fail-stop marker.
                    // Archive was exactly compared before removal; never delete it.
                    foreach(var kind in new[]{PostfixOutcomeLog.Bounce,PostfixOutcomeLog.Defer})
                        for(var slot=MaximumOutcomesPerKind-1;slot>=0;slot--)
                            File.Delete(Path.Combine(source,$"{name}.{SlotName(kind,slot)}.outcome"));
                    File.Delete(Path.Combine(source,name+".binding"));
                    File.Delete(ledger.ReceiptPath(candidate.Generation));
                    File.Delete(ledger.ReservationPath(candidate.Generation));
                    File.Move(marker,retired,overwrite:false);
                    ledger.ReadAll();
                    return PostfixArchiveRetirementResult.Retired;
                }
                finally { CryptographicOperations.ZeroMemory(reservation); }
            }
            finally { CryptographicOperations.ZeroMemory(receipt); }
        }
        finally { CryptographicOperations.ZeroMemory(contents); }
    }

    // Only the explicit recovery entry point can supply this plan. The archive
    // remains in private operator custody; no untrusted archive paths are extracted.
    private sealed record RetirementRecovery(Binding Binding,string MarkerName,Dictionary<string,byte[]> Expected);

    /// <summary>Finish an interrupted retirement only from a committed marker and
    /// independently verified archive custody. All surviving selected files must
    /// match the archive-derived plan; all unrelated state must validate first.
    /// No implicit promotion of marker temporaries or automatic recovery.</summary>
    public static PostfixArchiveRetirementResult RecoverInterruptedRetirement(string directory,string returnPath,
        string archiveDirectory,DateTimeOffset now,PostfixRetentionCandidate candidate,bool archiveCustodyConfirmed)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix archive requires Linux.");
        if(now.Offset!=TimeSpan.Zero || candidate.Generation==Guid.Empty ||
            candidate.ClosedAt.Offset!=TimeSpan.Zero || candidate.ClosedAt<=DateTimeOffset.UnixEpoch ||
            candidate.ClosedAt>now || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            string.IsNullOrWhiteSpace(archiveDirectory) || !Path.IsPathFullyQualified(archiveDirectory))
            throw new ArgumentException("Invalid retirement recovery configuration.");
        if(!archiveCustodyConfirmed || now-candidate.ClosedAt<MinimumRetention)
            return PostfixArchiveRetirementResult.Rejected;
        var source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var archive=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        if(source==archive || IsWithin(source,archive) || IsWithin(archive,source))
            throw new ArgumentException("Separate non-nested archive directory required.");
        var info=new DirectoryInfo(archive);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(archive)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Private archive directory required.");
        var name=candidate.Generation.ToString("N");
        var target=Path.Combine(archive,name+".archive");
        RejectPartialArchive(target+".tmp");
        var bytes=ReadBoundedFile(target,MaximumArchiveBytes);
        var expected=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        try
        {
            var parser=new PostfixSnapshotEvidence(returnPath);
            VerifyArchiveBytes(bytes,parser,candidate.Generation,expected);
            var closure=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(40,8));
            if(closure!=candidate.ClosedAt.UtcDateTime.Ticks)
                return PostfixArchiveRetirementResult.Conflict;
            var binding=ParseBindingRecord(name+".binding",expected[name+".binding"],parser,out var envelope);
            try
            {
                if(envelope is null) throw new InvalidOperationException("Recovery requires retained original.");
            }
            finally { if(envelope is not null) CryptographicOperations.ZeroMemory(envelope); }
            var receipt=Encoding.ASCII.GetBytes(ReceiptText(candidate,Convert.ToHexString(SHA256.HashData(bytes))));
            expected.Add(name+".receipt",receipt);
            var reservation=ReservationBytes(binding,receipt);
            expected.Add(name+".reservation",reservation);
            var markerName=name+".retiring";
            var checksum=Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(reservation))+"\n");
            var markerBytes=new byte[reservation.Length+checksum.Length];
            reservation.CopyTo(markerBytes,0);
            checksum.CopyTo(markerBytes,reservation.Length);
            expected.Add(markerName,markerBytes);
            var recovery=new RetirementRecovery(binding,markerName,expected);
            var inventory=new InventoryBuilder();
            using var ledger=new PostfixGenerationLedger(source,returnPath,MaximumEntries,null,inventory,recovery);
            if(inventory.Build().UncertainFiles.Count!=0)
                return PostfixArchiveRetirementResult.Rejected;
            // Recheck the archive immediately before mutation, while owning source.
            RejectPartialArchive(target+".tmp");
            if(!ArchiveEquals(target,bytes)) return PostfixArchiveRetirementResult.Conflict;
            foreach(var kind in new[]{PostfixOutcomeLog.Bounce,PostfixOutcomeLog.Defer})
                for(var slot=MaximumOutcomesPerKind-1;slot>=0;slot--)
                {
                    var filename=$"{name}.{SlotName(kind,slot)}.outcome";
                    if(expected.ContainsKey(filename)) File.Delete(Path.Combine(source,filename));
                }
            File.Delete(Path.Combine(source,name+".binding"));
            File.Delete(ledger.ReceiptPath(candidate.Generation));
            File.Delete(ledger.ReservationPath(candidate.Generation));
            File.Move(Path.Combine(source,markerName),ledger.RetiredPath(candidate.Generation),overwrite:false);
            ledger.ReadAll();
            return PostfixArchiveRetirementResult.Retired;
        }
        finally
        {
            foreach(var payload in expected.Values) CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private string RetiredPath(Guid generation)=>Path.Combine(directory,$"{generation:N}.retired");

    private sealed record RetiredIdentity(Binding Binding,PostfixRetentionCandidate Candidate,string ArchiveDigest);

    private RetiredIdentity ReadTombstone(string path)
    {
        var name=Path.GetFileName(path);
        if(!Guid.TryParseExact(name[..^".retired".Length],"N",out var generation) ||
            generation==Guid.Empty || path!=RetiredPath(generation))
            throw new InvalidOperationException("Invalid retired identity name.");
        var bytes=ReadBoundedFile(path,MaximumTombstoneBytes);
        try
        {
            if(bytes.Length<=65 || !bytes.AsSpan(bytes.Length-65).SequenceEqual(
                Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0,bytes.Length-65)))+"\n")))
                throw new InvalidOperationException("Invalid retired identity checksum.");
            var headerEnd=0;
            for(var i=0;i<6;i++)
            {
                var next=Array.IndexOf(bytes,(byte)10,headerEnd);
                if(next<0 || next>=MaximumHeaderBytes)
                    throw new InvalidOperationException("Invalid retired identity header.");
                headerEnd=next+1;
            }
            if(headerEnd>=bytes.Length-65) throw new InvalidOperationException("Missing retired receipt.");
            var header=bytes[..headerEnd];
            Binding binding;
            try
            {
                binding=ParseBindingRecord($"{generation:N}.binding",header,parser,out var snapshot);
                if(snapshot is not null)
                {
                    CryptographicOperations.ZeroMemory(snapshot);
                    throw new InvalidOperationException("Unexpected retired payload.");
                }
            }
            finally { CryptographicOperations.ZeroMemory(header); }
            var receipt=bytes.AsSpan(headerEnd,bytes.Length-65-headerEnd);
            var fields=Encoding.ASCII.GetString(receipt).Split('\n');
            if(fields.Length!=5 || fields[0]!="1" || fields[4]!="" ||
                fields[1]!=generation.ToString("N") ||
                !long.TryParse(fields[2],NumberStyles.None,CultureInfo.InvariantCulture,out var ticks) ||
                ticks<=DateTime.UnixEpoch.Ticks || ticks>DateTime.MaxValue.Ticks ||
                fields[3].Length!=64 || fields[3].Any(c=>c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
                throw new InvalidOperationException("Invalid retired receipt.");
            var candidate=new PostfixRetentionCandidate(generation,new DateTimeOffset(ticks,TimeSpan.Zero));
            if(!receipt.SequenceEqual(Encoding.ASCII.GetBytes(ReceiptText(candidate,fields[3]))))
                throw new InvalidOperationException("Noncanonical retired receipt.");
            return new(binding,candidate,fields[3]);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private string ReservationPath(Guid generation)=>Path.Combine(directory,$"{generation:N}.reservation");

    // Canonical digest-only original header followed by the exact canonical receipt.
    // These are private identity metadata, not retained envelope or outcome bytes.
    private static byte[] ReservationBytes(Binding binding,byte[] receipt)
    {
        var header=Encoding.ASCII.GetBytes(Encode(binding,1));
        try
        {
            var bytes=new byte[header.Length+receipt.Length];
            header.CopyTo(bytes,0);
            receipt.CopyTo(bytes,header.Length);
            return bytes;
        }
        finally { CryptographicOperations.ZeroMemory(header); }
    }

    private void ValidateReservation(string path,List<Binding> entries)
    {
        var name=Path.GetFileName(path);
        if(!Guid.TryParseExact(name[..^".reservation".Length],"N",out var generation) || generation==Guid.Empty ||
            path!=ReservationPath(generation))
            throw new InvalidOperationException("Invalid archive reservation identity.");
        var owner=entries.SingleOrDefault(x=>x.Identity.Generation==generation);
        if(owner is null) throw new InvalidOperationException("Orphan archive reservation.");
        // ReadAll has already validated every receipt against its retained source.
        var receipt=ReadBoundedFile(ReceiptPath(generation),MaximumHeaderBytes);
        try
        {
            var expected=ReservationBytes(owner,receipt);
            try
            {
                var actual=ReadBoundedFile(path,2*MaximumHeaderBytes);
                try
                {
                    if(!actual.AsSpan().SequenceEqual(expected))
                        throw new InvalidOperationException("Archive reservation source mismatch.");
                }
                finally { CryptographicOperations.ZeroMemory(actual); }
            }
            finally { CryptographicOperations.ZeroMemory(expected); }
        }
        finally { CryptographicOperations.ZeroMemory(receipt); }
    }

    private static void RejectPartialArchive(string temporary)
    {
        if(File.Exists(temporary) || Directory.Exists(temporary) || new FileInfo(temporary).LinkTarget is not null)
            throw new InvalidOperationException("Incomplete archive publication.");
    }

    private static bool ArchiveEquals(string path,byte[] contents)
    {
        CheckFile(path);
        if(new FileInfo(path).Length!=contents.Length) return false;
        var existing=ReadBoundedFile(path,contents.Length);
        try { return existing.AsSpan().SequenceEqual(contents); }
        finally { CryptographicOperations.ZeroMemory(existing); }
    }

    private static byte[] BuildArchive(string source,PostfixRetentionCandidate candidate,long? expectedBytes=null)
    {
        var name=candidate.Generation.ToString("N");
        var paths=new List<string>{Path.Combine(source,name+".binding")};
        foreach(var kind in new[]{PostfixOutcomeLog.Bounce,PostfixOutcomeLog.Defer})
            for(var slot=0;slot<MaximumOutcomesPerKind;slot++)
            {
                var path=Path.Combine(source,$"{name}.{SlotName(kind,slot)}.outcome");
                if(File.Exists(path)) paths.Add(path);
            }
        // Fixed bounded allocation avoids leaving abandoned sensitive growth buffers.
        using var buffer=new MemoryStream(MaximumArchiveBytes);
        try
        {
            using(var writer=new BinaryWriter(buffer,Encoding.ASCII,leaveOpen:true))
            {
                writer.Write(Encoding.ASCII.GetBytes("RCSARCH1"));
                writer.Write(Encoding.ASCII.GetBytes(name));
                writer.Write(candidate.ClosedAt.UtcDateTime.Ticks);
                writer.Write(paths.Count);
                long total=0;
                foreach(var path in paths)
                {
                    var bytes=ReadBoundedFile(path,MaximumHeaderBytes+MaximumEnvelopeBytes);
                    try
                    {
                        var filename=Encoding.ASCII.GetBytes(Path.GetFileName(path));
                        writer.Write(filename.Length);
                        writer.Write(filename);
                        writer.Write(bytes.Length);
                        writer.Write(bytes);
                        total+=bytes.Length;
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                if(expectedBytes is not null && total!=expectedBytes)
                    throw new InvalidOperationException("Archive source changed.");
                writer.Flush();
                writer.Write(SHA256.HashData(buffer.GetBuffer().AsSpan(0,checked((int)buffer.Length))));
                writer.Flush();
            }
            return buffer.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
    }

    private string ReceiptPath(Guid generation)=>Path.Combine(directory,$"{generation:N}.receipt");

    private static string ReceiptText(PostfixRetentionCandidate candidate,string digest)=>
        $"1\n{candidate.Generation:N}\n{candidate.ClosedAt.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture)}\n{digest}\n";

    private void ValidateReceipt(string path,List<Binding> entries)
    {
        var receipt=ReadBoundedFile(path,MaximumHeaderBytes);
        try
        {
            var raw=Encoding.ASCII.GetString(receipt);
            var fields=raw.Split('\n');
            if(fields.Length!=5 || fields[0]!="1" || fields[4]!="" ||
                !Guid.TryParseExact(fields[1],"N",out var generation) || generation==Guid.Empty ||
                path!=ReceiptPath(generation) ||
                !long.TryParse(fields[2],NumberStyles.None,CultureInfo.InvariantCulture,out var ticks) ||
                ticks<=DateTime.UnixEpoch.Ticks || ticks>DateTime.MaxValue.Ticks ||
                fields[3].Length!=64 || fields[3].Any(c=>c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
                throw new InvalidOperationException("Invalid archive receipt.");
            var candidate=new PostfixRetentionCandidate(generation,new DateTimeOffset(ticks,TimeSpan.Zero));
            if(!receipt.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(ReceiptText(candidate,fields[3]))))
                throw new InvalidOperationException("Noncanonical archive receipt.");
            var owner=entries.SingleOrDefault(x=>x.Identity.Generation==generation);
            if(owner is null) throw new InvalidOperationException("Orphan archive receipt.");
            var actual=ReadBinding(PathFor(owner),out var envelope);
            try
            {
                if(actual!=owner || envelope is null) throw new InvalidOperationException("Receipt requires retained original.");
            }
            finally { if(envelope is not null) CryptographicOperations.ZeroMemory(envelope); }
            var contents=BuildArchive(directory,candidate);
            try
            {
                if(Convert.ToHexString(SHA256.HashData(contents))!=fields[3])
                    throw new InvalidOperationException("Archive receipt source mismatch.");
            }
            finally { CryptographicOperations.ZeroMemory(contents); }
        }
        finally { CryptographicOperations.ZeroMemory(receipt); }
    }

    /// <summary>Independently verify one immutable archive without reading the source
    /// ledger, extracting files or authorizing restoration/deletion. Digest and strict
    /// record consistency are not proof of provenance or truth of closure assertions.</summary>
    public static PostfixArchiveVerification VerifyArchive(string archiveDirectory,string returnPath,Guid generation)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Postfix archive requires Linux.");
        if(generation==Guid.Empty || string.IsNullOrWhiteSpace(archiveDirectory) ||
            !Path.IsPathFullyQualified(archiveDirectory))
            throw new ArgumentException("Invalid archive verification configuration.");
        var archive=Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveDirectory));
        var info=new DirectoryInfo(archive);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(archive)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Private archive directory required.");
        var parser=new PostfixSnapshotEvidence(returnPath);
        var name=generation.ToString("N");
        var path=Path.Combine(archive,name+".archive");
        var temporary=path+".tmp";
        if(File.Exists(temporary) || Directory.Exists(temporary) || new FileInfo(temporary).LinkTarget is not null)
            throw new InvalidOperationException("Incomplete archive publication.");
        var bytes=ReadBoundedFile(path,MaximumArchiveBytes);
        try { return VerifyArchiveBytes(bytes,parser,generation); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static PostfixArchiveVerification VerifyArchiveBytes(byte[] bytes,PostfixSnapshotEvidence parser,Guid generation,
        Dictionary<string,byte[]>? records=null)
    {
        const int maxRecords=1+2*MaximumOutcomesPerKind;
        const int maxRecord=MaximumHeaderBytes+MaximumEnvelopeBytes;
        var name=generation.ToString("N");
        byte[]? envelope=null;
        try
        {
            if(bytes.Length<84 || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(bytes.AsSpan(0,bytes.Length-32)),bytes.AsSpan(bytes.Length-32)))
                throw new InvalidOperationException("Invalid archive digest.");
            using var stream=new MemoryStream(bytes,0,bytes.Length-32,writable:false);
            using var reader=new BinaryReader(stream,Encoding.ASCII);
            if(!ReadExact(reader,8).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes("RCSARCH1")) ||
                !ReadExact(reader,32).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(name)))
                throw new InvalidOperationException("Invalid archive identity.");
            var closure=reader.ReadInt64();
            if(closure<=DateTime.UnixEpoch.Ticks || closure>DateTime.MaxValue.Ticks)
                throw new InvalidOperationException("Invalid asserted closure time.");
            var count=reader.ReadInt32();
            if(count is <1 or >maxRecords) throw new InvalidOperationException("Invalid archive record count.");
            Binding? binding=null;
            long total=0;
            var priorKind=-1;
            var nextSlots=new int[2];
            var digests=new HashSet<(PostfixOutcomeLog Kind,string Digest)>();
            for(var i=0;i<count;i++)
            {
                var nameLength=reader.ReadInt32();
                if(nameLength is <1 or >64) throw new InvalidOperationException("Invalid archive filename length.");
                var filename=Encoding.ASCII.GetString(ReadExact(reader,nameLength));
                if(!TryPublicationSelection(filename,out var selection) || selection.Generation!=generation)
                    throw new InvalidOperationException("Invalid archive record identity.");
                var size=reader.ReadInt32();
                if(size is <1 or >maxRecord) throw new InvalidOperationException("Invalid archive record length.");
                var payload=ReadExact(reader,size);
                try
                {
                    if(i==0)
                    {
                        if(selection.Kind is not null) throw new InvalidOperationException("Missing original binding.");
                        binding=ParseBindingRecord(filename,payload,parser,out envelope);
                        if(envelope is null) throw new InvalidOperationException("Archive requires retained original.");
                    }
                    else
                    {
                        if(selection.Kind is not PostfixOutcomeLog kind || binding is null || envelope is null)
                            throw new InvalidOperationException("Invalid archive outcome.");
                        var kindOrder=kind==PostfixOutcomeLog.Bounce?0:1;
                        if(kindOrder<priorKind || selection.Slot!=nextSlots[kindOrder])
                            throw new InvalidOperationException("Invalid archive outcome history.");
                        priorKind=kindOrder;
                        nextSlots[kindOrder]++;
                        var outcome=ParseOutcomeRecord(payload,binding,kind,selection.Slot,envelope,parser);
                        try
                        {
                            if(!digests.Add((kind,Convert.ToHexString(SHA256.HashData(outcome)))))
                                throw new InvalidOperationException("Duplicate archive outcome.");
                        }
                        finally { CryptographicOperations.ZeroMemory(outcome); }
                    }
                    records?.Add(filename,payload.ToArray());
                    total+=size;
                }
                finally { CryptographicOperations.ZeroMemory(payload); }
            }
            if(stream.Position!=stream.Length) throw new InvalidOperationException("Unexpected archive trailing bytes.");
            return new(1,count-1,total);
        }
        finally
        {
            if(envelope is not null) CryptographicOperations.ZeroMemory(envelope);
        }
    }

    private static byte[] ReadExact(BinaryReader reader,int length)
    {
        var bytes=reader.ReadBytes(length);
        if(bytes.Length==length) return bytes;
        CryptographicOperations.ZeroMemory(bytes);
        throw new InvalidOperationException("Truncated archive record.");
    }

    private static bool IsWithin(string child,string parent)=>
        child.StartsWith(Path.EndsInDirectorySeparator(parent)?parent:parent+Path.DirectorySeparatorChar,StringComparison.Ordinal);

    private static byte[] ReadBoundedFile(string path,int maximum)
    {
        CheckFile(path);
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
        if(file.Length is <1 || file.Length>maximum)
            throw new InvalidOperationException("Invalid archive source size.");
        var bytes=new byte[(int)file.Length];
        try
        {
            file.ReadExactly(bytes);
            if(file.ReadByte()!=-1) throw new InvalidOperationException("Archive source changed.");
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    private sealed class InventoryBuilder
    {
        public int OriginalBindings;
        public int LegacyBindings;
        public int OutcomeSnapshots;
        public int SealedGenerations;
        public int ReservedGenerations;
        public int RetiredGenerations;
        public long CommittedBytes;
        public readonly Dictionary<Guid,(bool Legacy,long Bytes)> Generations=[];
        private readonly List<PostfixLedgerUncertainFile> uncertain=[];
        public void Add(string name,bool held,long bytes)
        {
            if(!TryPublicationSelection(name,out var selection))
                throw new InvalidOperationException("Unexpected uncertain publication.");
            uncertain.Add(new(selection,held,bytes));
        }

        public PostfixLedgerInventory Build()=>new(OriginalBindings,LegacyBindings,OutcomeSnapshots,
            CommittedBytes,Array.AsReadOnly(uncertain.OrderBy(x=>PublicationName(x.Publication),StringComparer.Ordinal)
                .ThenBy(x=>x.Held).ToArray())) { SealedGenerations=SealedGenerations,ReservedGenerations=ReservedGenerations,RetiredGenerations=RetiredGenerations };
    }

    private static string PublicationName(PostfixIncompletePublication selection)
    {
        var (generation,kind,slot)=selection;
        if(generation==Guid.Empty || slot<0 || slot>=MaximumOutcomesPerKind ||
            (kind is null && slot!=0) || (kind is not null && !Enum.IsDefined(kind.Value)))
            throw new ArgumentException("Invalid incomplete publication identity.");
        return kind is null?$"{generation:N}.binding":$"{generation:N}.{SlotName(kind.Value,slot)}.outcome";
    }

    public PostfixGenerationRegistration Register(PostfixRecordIdentity identity,Guid token,ReadOnlyMemory<byte> envelope)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(envelope.Length is <1 or >MaximumEnvelopeBytes) return PostfixGenerationRegistration.Rejected;
            var copy=envelope.ToArray();
            try
            {
                var proposed=Prepare(identity,token,copy);
                if(proposed is null) return PostfixGenerationRegistration.Rejected;
                var retired=new List<Binding>();
                var entries=ReadAll(retiredBindings:retired);
                if(retired.Any(x=>Collides(x,proposed))) return PostfixGenerationRegistration.Conflict;
                if(entries.Contains(proposed)) return PostfixGenerationRegistration.AlreadyRegistered;
                if(entries.Any(x=>Collides(x,proposed)) || File.Exists(PathFor(proposed)+".held"))
                    return PostfixGenerationRegistration.Conflict;
                if(entries.Count>=capacity) return PostfixGenerationRegistration.Full;
                Publish(proposed,copy);
                return PostfixGenerationRegistration.Stored;
            }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }
    }

    public bool Matches(PostfixRecordIdentity identity,Guid token,ReadOnlyMemory<byte> envelope)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            var proposed=Prepare(identity,token,envelope);
            return proposed is not null && ReadAll().Contains(proposed);
        }
    }

    /// <summary>Returns a fresh caller-owned snapshot only for an exact retained identity
    /// and token. Legacy digest-only entries return null; never upgrade or re-attest.
    /// Caller must protect and erase returned bytes after use.</summary>
    public byte[]? ReadOriginal(PostfixRecordIdentity identity,Guid token)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(!PostfixSnapshotEvidence.ValidIdentity(identity) || token==Guid.Empty) return null;
            var binding=ReadAll().SingleOrDefault(x=>x.Identity==identity && x.Token==token);
            if(binding is null) return null;
            var actual=ReadBinding(PathFor(binding),out var snapshot);
            if(actual==binding) return snapshot;
            if(snapshot is not null) CryptographicOperations.ZeroMemory(snapshot);
            throw new InvalidOperationException("Generation binding changed.");
        }
    }

    /// <summary>Retain an independently verified structured outcome for an exact
    /// registered original. Matching snapshots do not establish provenance.
    /// Legacy slot zero; conflicting replacements are denied.</summary>
    public PostfixGenerationRegistration RegisterOutcome(PostfixRecordIdentity identity,Guid token,
        PostfixRecordIdentity outcomeIdentity,PostfixOutcomeLog kind,ReadOnlyMemory<byte> outcome)=>
        RegisterOutcome(identity,token,outcomeIdentity,kind,0,outcome);

    /// <summary>Explicit contiguous immutable capture slot, not proof of event chronology.
    /// No implicit latest selection, replay into another slot or automatic eviction.</summary>
    public PostfixGenerationRegistration RegisterOutcome(PostfixRecordIdentity identity,Guid token,
        PostfixRecordIdentity outcomeIdentity,PostfixOutcomeLog kind,int slot,ReadOnlyMemory<byte> outcome)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(identity!=outcomeIdentity || !Enum.IsDefined(kind) || slot<0 || slot>=MaximumOutcomesPerKind ||
                outcome.Length is <1 or >MaximumEnvelopeBytes) return PostfixGenerationRegistration.Rejected;
            var envelope=ReadOriginal(identity,token);
            if(envelope is null) return PostfixGenerationRegistration.Rejected;
            var copy=outcome.ToArray();
            try
            {
                if(parser.Derive(identity,envelope,outcomeIdentity,kind,copy)?.FeedbackToken!=token)
                    return PostfixGenerationRegistration.Rejected;
                var binding=Prepare(identity,token,envelope)!;
                var path=OutcomePath(binding,kind,slot);
                if(File.Exists(path))
                {
                    var existing=ReadOutcomeFile(path,binding,kind,slot,envelope);
                    try
                    {
                        return existing.AsSpan().SequenceEqual(copy)?
                            PostfixGenerationRegistration.AlreadyRegistered:PostfixGenerationRegistration.Conflict;
                    }
                    finally { CryptographicOperations.ZeroMemory(existing); }
                }
                if(File.Exists(path+".held") || File.Exists(ReceiptPath(identity.Generation)))
                    return PostfixGenerationRegistration.Conflict;
                for(var prior=0;prior<slot;prior++)
                {
                    var priorPath=OutcomePath(binding,kind,prior);
                    if(!File.Exists(priorPath)) return PostfixGenerationRegistration.Rejected;
                    var retained=ReadOutcomeFile(priorPath,binding,kind,prior,envelope);
                    try
                    {
                        if(retained.AsSpan().SequenceEqual(copy)) return PostfixGenerationRegistration.Conflict;
                    }
                    finally { CryptographicOperations.ZeroMemory(retained); }
                }
                PublishFile(path,Encoding.ASCII.GetBytes(OutcomeHeader(binding,kind,slot,copy)),copy);
                return PostfixGenerationRegistration.Stored;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(copy);
                CryptographicOperations.ZeroMemory(envelope);
            }
        }
    }

    /// <summary>Returns a fresh caller-owned snapshot for the exact generation, token
    /// and outcome kind. No attestation or source deletion. Caller must erase bytes.</summary>
    public byte[]? ReadOutcome(PostfixRecordIdentity identity,Guid token,PostfixOutcomeLog kind)=>
        ReadOutcome(identity,token,kind,0);

    public byte[]? ReadOutcome(PostfixRecordIdentity identity,Guid token,PostfixOutcomeLog kind,int slot)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(!Enum.IsDefined(kind) || slot<0 || slot>=MaximumOutcomesPerKind) return null;
            var envelope=ReadOriginal(identity,token);
            if(envelope is null) return null;
            try
            {
                var binding=Prepare(identity,token,envelope)!;
                var path=OutcomePath(binding,kind,slot);
                return File.Exists(path)?ReadOutcomeFile(path,binding,kind,slot,envelope):null;
            }
            finally { CryptographicOperations.ZeroMemory(envelope); }
        }
    }

    // Internal collector bridge: select retained evidence under one owner gate.
    // The independently trusted caller chooses the exact generation and slot,
    // never from report fields. The collector parser enforces its own return path.
    internal RelayOutcomeEvidence? ReadRetainedEvidence(PostfixRecordIdentity identity,Guid token,
        PostfixOutcomeLog kind,int slot,PostfixSnapshotEvidence collectorParser)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(!PostfixSnapshotEvidence.ValidIdentity(identity) || token==Guid.Empty ||
                !Enum.IsDefined(kind) || slot<0 || slot>=MaximumOutcomesPerKind) return null;
            var inventory=new InventoryBuilder();
            var entries=ReadAll(inventory:inventory);
            if(inventory.Build().UncertainFiles.Count!=0) return null;
            var binding=entries.SingleOrDefault(x=>x.Identity==identity && x.Token==token);
            if(binding is null) return null; // Includes retired and unknown generations.
            var actual=ReadBinding(PathFor(binding),out var envelope);
            try
            {
                if(actual!=binding) throw new InvalidOperationException("Generation binding changed.");
                if(envelope is null) return null; // Legacy digest-only binding.
                var path=OutcomePath(binding,kind,slot);
                if(!File.Exists(path)) return null;
                var outcome=ReadOutcomeFile(path,binding,kind,slot,envelope);
                try
                {
                    var evidence=collectorParser.Derive(identity,envelope,identity,kind,outcome);
                    return evidence?.FeedbackToken==token?evidence:null;
                }
                finally { CryptographicOperations.ZeroMemory(outcome); }
            }
            finally { if(envelope is not null) CryptographicOperations.ZeroMemory(envelope); }
        }
    }

    private static string KindName(PostfixOutcomeLog kind)=>kind switch
    {
        PostfixOutcomeLog.Bounce=>"bounce",PostfixOutcomeLog.Defer=>"defer",
        _=>throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string SlotName(PostfixOutcomeLog kind,int slot)=>slot switch
    {
        0=>KindName(kind),1=>KindName(kind)+".1",2=>KindName(kind)+".2",
        _=>throw new ArgumentOutOfRangeException(nameof(slot))
    };

    private string OutcomePath(Binding binding,PostfixOutcomeLog kind,int slot)=>
        Path.Combine(directory,$"{binding.Identity.Generation:N}.{SlotName(kind,slot)}.outcome");

    private static string OutcomeHeader(Binding binding,PostfixOutcomeLog kind,int slot,ReadOnlySpan<byte> outcome)=>
        $"{(slot==0?"1":"2")}\n{binding.Identity.Generation:N}\n{binding.Token:N}\n{binding.Digest}\n{SlotName(kind,slot)}\n{Convert.ToHexString(SHA256.HashData(outcome))}\n";

    private byte[] ReadOutcomeFile(string path,Binding binding,PostfixOutcomeLog kind,int slot,byte[] envelope)
    {
        var bytes=ReadBoundedFile(path,MaximumHeaderBytes+MaximumEnvelopeBytes);
        try { return ParseOutcomeRecord(bytes,binding,kind,slot,envelope,parser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] ParseOutcomeRecord(byte[] bytes,Binding binding,PostfixOutcomeLog kind,int slot,
        byte[] envelope,PostfixSnapshotEvidence parser)
    {
        var headerEnd=0;
        for(var i=0;i<6;i++)
        {
            var next=Array.IndexOf(bytes,(byte)10,headerEnd);
            if(next<0 || next>=MaximumHeaderBytes) throw new InvalidOperationException("Invalid retained outcome header.");
            headerEnd=next+1;
        }
        var outcome=bytes.AsMemory(headerEnd);
        if(outcome.Length is <1 or >MaximumEnvelopeBytes ||
            !bytes.AsSpan(0,headerEnd).SequenceEqual(Encoding.ASCII.GetBytes(OutcomeHeader(binding,kind,slot,outcome.Span))) ||
            parser.Derive(binding.Identity,envelope,binding.Identity,kind,outcome)?.FeedbackToken!=binding.Token)
            throw new InvalidOperationException("Invalid retained outcome binding.");
        return outcome.ToArray();
    }

    private sealed record Binding(PostfixRecordIdentity Identity,Guid Token,string Digest);

    private Binding? Prepare(PostfixRecordIdentity identity,Guid token,ReadOnlyMemory<byte> envelope)
    {
        if(envelope.Length is <1 or >MaximumEnvelopeBytes) return null;
        var copy=envelope.ToArray();
        try
        {
            return parser.MatchesOriginalEnvelope(identity,copy,token)?
                new(identity,token,Convert.ToHexString(SHA256.HashData(copy))):null;
        }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    private static bool Collides(Binding a,Binding b)=>
        a.Identity.Generation==b.Identity.Generation || a.Token==b.Token ||
        (a.Identity.Instance==b.Identity.Instance && a.Identity.QueueId==b.Identity.QueueId);

    private static string Encode(Binding binding,int version)=>
        $"{version}\n{binding.Identity.Instance}\n{binding.Identity.QueueId}\n{binding.Identity.Generation:N}\n{binding.Token:N}\n{binding.Digest}\n";

    private string PathFor(Binding binding)=>Path.Combine(directory,$"{binding.Identity.Generation:N}.binding");

    private void Publish(Binding binding,byte[] envelope)=>
        PublishFile(PathFor(binding),Encoding.ASCII.GetBytes(Encode(binding,2)),envelope);

    private static void PublishFile(string path,byte[] header,byte[] payload)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var temporary=path+".tmp";
        using(var file=new FileStream(temporary,new FileStreamOptions
        {
            Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
            UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough
        }))
        {
            file.Write(header);
            file.Write(payload);
            file.Flush(flushToDisk:true);
        }
        // Interrupted publication is retained and blocks reopening. Never silently
        // discard it or publish it without an operator recovery policy.
        File.Move(temporary,path,overwrite:false);
    }

    private List<Binding> ReadAll(IReadOnlySet<string>? selectedTemporaries=null,InventoryBuilder? inventory=null,List<Binding>? retiredBindings=null,RetirementRecovery? recovery=null)
    {
        CheckDirectory();
        var entries=new List<Binding>();
        var outcomes=new List<string>();
        var receipts=new List<string>();
        var reservations=new List<string>();
        var retired=new List<Binding>();
        if(recovery is not null) retired.Add(recovery.Binding);
        var markerFound=false;
        var held=0;
        var selectedFound=0;
        var inspectedTemporaries=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var name=Path.GetFileName(path);
            if(name==".generation.lock") continue;
            if(recovery is not null && recovery.Expected.TryGetValue(name,out var expectedBytes))
            {
                if(!ArchiveEquals(path,expectedBytes))
                    throw new InvalidOperationException("Retirement recovery residual mismatch.");
                if(name==recovery.MarkerName) markerFound=true;
                continue;
            }
            if(selectedTemporaries?.Contains(name)==true)
            {
                CheckHeldFile(path);
                selectedFound++;
                continue;
            }
            if(inventory is not null && name.EndsWith(".tmp",StringComparison.Ordinal))
            {
                if(++inspectedTemporaries>MaximumHeldFiles || !CanonicalPublicationName(name[..^4]))
                    throw new InvalidOperationException("Unexpected temporary publication.");
                CheckHeldFile(path);
                inventory.Add(name[..^4],false,new FileInfo(path).Length);
                continue;
            }
            if(name.EndsWith(".held",StringComparison.Ordinal))
            {
                if(++held>MaximumHeldFiles || !CanonicalPublicationName(name[..^5]))
                    throw new InvalidOperationException("Unexpected held publication.");
                CheckHeldFile(path);
                inventory?.Add(name[..^5],true,new FileInfo(path).Length);
                continue;
            }
            if(path.EndsWith(".retired",StringComparison.Ordinal))
            {
                if(retired.Count>=MaximumRetiredGenerations)
                    throw new InvalidOperationException("Retired identity capacity exceeded.");
                retired.Add(ReadTombstone(path).Binding);
                continue;
            }
            if(path.EndsWith(".reservation",StringComparison.Ordinal))
            {
                if(reservations.Count>=MaximumEntries)
                    throw new InvalidOperationException("Archive reservation capacity exceeded.");
                reservations.Add(path);
                continue;
            }
            if(path.EndsWith(".receipt",StringComparison.Ordinal))
            {
                if(receipts.Count>=MaximumEntries) throw new InvalidOperationException("Archive receipt capacity exceeded.");
                receipts.Add(path);
                continue;
            }
            if(path.EndsWith(".outcome",StringComparison.Ordinal))
            {
                if(outcomes.Count>=MaximumEntries*2*MaximumOutcomesPerKind)
                    throw new InvalidOperationException("Generation outcome capacity exceeded.");
                outcomes.Add(path);
                continue;
            }
            if(entries.Count>=MaximumEntries || !path.EndsWith(".binding",StringComparison.Ordinal))
                throw new InvalidOperationException("Incomplete or unexpected generation ledger state.");
            var binding=ReadBinding(path,out var snapshot);
            if(entries.Any(x=>Collides(x,binding)))
            {
                if(snapshot is not null) CryptographicOperations.ZeroMemory(snapshot);
                throw new InvalidOperationException("Conflicting generation ledger state.");
            }
            if(inventory is not null)
            {
                inventory.OriginalBindings++;
                if(snapshot is null) inventory.LegacyBindings++;
                var length=new FileInfo(path).Length;
                inventory.CommittedBytes+=length;
                inventory.Generations.Add(binding.Identity.Generation,(snapshot is null,length));
            }
            if(snapshot is not null) CryptographicOperations.ZeroMemory(snapshot);
            entries.Add(binding);
        }
        if(recovery is not null && !markerFound)
            throw new InvalidOperationException("Missing committed retirement marker.");
        if(selectedFound+held>MaximumHeldFiles)
            throw new InvalidOperationException("Held publication capacity exceeded.");
        var expected=new Dictionary<string,(Binding Binding,PostfixOutcomeLog Kind,int Slot)>(StringComparer.Ordinal);
        foreach(var binding in entries)
            foreach(var kind in new[]{PostfixOutcomeLog.Bounce,PostfixOutcomeLog.Defer})
                for(var slot=0;slot<MaximumOutcomesPerKind;slot++)
                    expected.Add(OutcomePath(binding,kind,slot),(binding,kind,slot));
        var present=outcomes.ToHashSet(StringComparer.Ordinal);
        // Validate every name and slot before grouping. One fresh original read per
        // generation with outcomes; never cache evidence across scans or operations.
        foreach(var path in outcomes)
        {
            if(!expected.TryGetValue(path,out var owner))
                throw new InvalidOperationException("Orphan generation outcome.");
            for(var prior=0;prior<owner.Slot;prior++)
                if(!present.Contains(OutcomePath(owner.Binding,owner.Kind,prior)))
                    throw new InvalidOperationException("Incomplete generation outcome history.");
        }
        foreach(var group in outcomes.GroupBy(path=>expected[path].Binding))
        {
            var binding=group.Key;
            var actual=ReadBinding(PathFor(binding),out var envelope);
            try
            {
                if(actual!=binding || envelope is null)
                    throw new InvalidOperationException("Outcome requires a retained original envelope.");
                var digests=new HashSet<(PostfixOutcomeLog Kind,string Digest)>();
                foreach(var path in group)
                {
                    var owner=expected[path];
                    var snapshot=ReadOutcomeFile(path,binding,owner.Kind,owner.Slot,envelope);
                    try
                    {
                        if(!digests.Add((owner.Kind,Convert.ToHexString(SHA256.HashData(snapshot)))))
                            throw new InvalidOperationException("Duplicate generation outcome history.");
                        if(inventory is not null)
                        {
                            inventory.OutcomeSnapshots++;
                            var length=new FileInfo(path).Length;
                            inventory.CommittedBytes+=length;
                            var generation=binding.Identity.Generation;
                            var totals=inventory.Generations[generation];
                            inventory.Generations[generation]=(totals.Legacy,totals.Bytes+length);
                        }
                    }
                    finally { CryptographicOperations.ZeroMemory(snapshot); }
                }
            }
            finally { if(envelope is not null) CryptographicOperations.ZeroMemory(envelope); }
        }
        // Keep the retired identities outside the live capacity and read/attestation set.
        var generations=new HashSet<Guid>();
        var tokens=new HashSet<Guid>();
        var queues=new HashSet<(string Instance,string Queue)>();
        foreach(var binding in entries.Concat(retired))
            if(!generations.Add(binding.Identity.Generation) || !tokens.Add(binding.Token) ||
                !queues.Add((binding.Identity.Instance,binding.Identity.QueueId)))
                throw new InvalidOperationException("Conflicting live or retired generation identity.");
        retiredBindings?.AddRange(retired);
        foreach(var receipt in receipts)
            ValidateReceipt(receipt,entries);
        foreach(var reservation in reservations)
            ValidateReservation(reservation,entries);
        if(inventory is not null)
        {
            inventory.SealedGenerations=receipts.Count;
            inventory.ReservedGenerations=reservations.Count;
            inventory.RetiredGenerations=retired.Count;
        }
        return entries;
    }

    private Binding ReadBinding(string path,out byte[]? snapshot)
    {
        snapshot=null;
        var bytes=ReadBoundedFile(path,MaximumHeaderBytes+MaximumEnvelopeBytes);
        try { return ParseBindingRecord(Path.GetFileName(path),bytes,parser,out snapshot); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static Binding ParseBindingRecord(string filename,byte[] bytes,PostfixSnapshotEvidence parser,out byte[]? snapshot)
    {
        snapshot=null;
        var headerEnd=0;
        for(var i=0;i<6;i++)
        {
            var next=Array.IndexOf(bytes,(byte)10,headerEnd);
            if(next<0 || next>=MaximumHeaderBytes)
                throw new InvalidOperationException("Invalid generation binding header.");
            headerEnd=next+1;
        }
        foreach(var b in bytes.AsSpan(0,headerEnd))
            if(b!=10 && (b<32 || b>126))
                throw new InvalidOperationException("Invalid generation binding header.");
        var raw=Encoding.ASCII.GetString(bytes,0,headerEnd);
        var fields=raw.Split('\n');
        if(fields.Length!=7 || fields[0] is not ("1" or "2") || fields[6]!="" ||
            !Guid.TryParseExact(fields[3],"N",out var generation) ||
            !Guid.TryParseExact(fields[4],"N",out var token) || token==Guid.Empty ||
            fields[5].Length!=64 || fields[5].Any(c=>c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidOperationException("Invalid generation binding.");
        var identity=new PostfixRecordIdentity(fields[1],fields[2],generation);
        var binding=new Binding(identity,token,fields[5]);
        var version=fields[0]=="1"?1:2;
        if(!PostfixSnapshotEvidence.ValidIdentity(identity) || raw!=Encode(binding,version) || filename!=$"{binding.Identity.Generation:N}.binding")
            throw new InvalidOperationException("Invalid generation binding identity.");
        var envelope=bytes.AsMemory(headerEnd);
        if(version==1)
        {
            if(!envelope.IsEmpty) throw new InvalidOperationException("Unexpected legacy binding content.");
            return binding;
        }
        if(!parser.MatchesOriginalEnvelope(identity,envelope,token) ||
            Convert.ToHexString(SHA256.HashData(envelope.Span))!=binding.Digest)
            throw new InvalidOperationException("Invalid retained original envelope.");
        snapshot=envelope.ToArray();
        return binding;
    }

    private static bool CanonicalPublicationName(string name)=>TryPublicationSelection(name,out _);

    private static bool TryPublicationSelection(string name,out PostfixIncompletePublication selection)
    {
        selection=default;
        var separator=name.IndexOf('.');
        if(separator!=32 || !Guid.TryParseExact(name[..separator],"N",out var generation) ||
            generation==Guid.Empty || name[..separator]!=generation.ToString("N")) return false;
        selection=name[(separator+1)..] switch
        {
            "binding"=>new(generation),
            "bounce.outcome"=>new(generation,PostfixOutcomeLog.Bounce),
            "defer.outcome"=>new(generation,PostfixOutcomeLog.Defer),
            "bounce.1.outcome"=>new(generation,PostfixOutcomeLog.Bounce,1),
            "bounce.2.outcome"=>new(generation,PostfixOutcomeLog.Bounce,2),
            "defer.1.outcome"=>new(generation,PostfixOutcomeLog.Defer,1),
            "defer.2.outcome"=>new(generation,PostfixOutcomeLog.Defer,2),
            _=>default
        };
        return selection.Generation!=Guid.Empty;
    }

    private static void CheckHeldFile(string path)
    {
        CheckFile(path);
        // Zero bytes is a possible interrupted creation. Do not interpret contents.
        if(new FileInfo(path).Length>MaximumHeaderBytes+MaximumEnvelopeBytes)
            throw new InvalidOperationException("Held publication exceeds supported size.");
    }

    private void CheckDirectory()
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var info=new DirectoryInfo(directory);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(directory)!=(PrivateFile|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Generation ledger requires a private non-symlink directory.");
    }

    private static void CheckFile(string path)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var info=new FileInfo(path);
        if(!info.Exists || info.LinkTarget is not null || File.GetUnixFileMode(path)!=PrivateFile)
            throw new InvalidOperationException("Invalid private generation ledger file.");
    }

    public override string ToString()=>"PostfixGenerationLedger [redacted]";

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed) return;
            disposed=true;
            ownership.Dispose();
        }
    }
}
