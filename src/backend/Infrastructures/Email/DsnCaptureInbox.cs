using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed record DsnCaptureInboxInventory(int Ready,int Staged,int Temporary,long CompleteBytes,long TemporaryBytes)
{
    public override string ToString()=>"DsnCaptureInboxInventory [redacted]";
}

/// <summary>Private producer-owned handoff, not proof of Postfix provenance.
/// All ancestors and the producer must be trusted. No public mailbox is an inbox.</summary>
[SupportedOSPlatform("linux")]
public static class DsnCaptureInbox
{
    public const int MaximumPackages=64;
    private const int MaximumHeader=512;
    private const int MaximumPackage=HmacRelayAttestationVerifier.MaximumWireBytes+MaximumHeader;
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    private sealed record Entry(string Id,string Path,bool Staged,bool Temporary=false);
    private sealed record Capture(PostfixRecordIdentity Identity,Guid Token,PostfixOutcomeLog Kind,int Slot,int Offset);

    // Only the trusted producer publishes new immutable files. Publication uses
    // a same-directory temporary under the shared producer/consumer lock.
    public static bool Publish(string inbox,string captureId,PostfixRecordIdentity identity,Guid token,
        PostfixOutcomeLog kind,int slot,string wireFile,bool provenanceConfirmed)
    {
        if(!provenanceConfirmed || !PostfixSnapshotEvidence.ValidIdentity(identity) || token==Guid.Empty ||
            !Enum.IsDefined(kind) || slot is <0 or >=PostfixGenerationLedger.MaximumOutcomesPerKind)
            throw new ArgumentException("Explicit capture provenance required.");
        ProtectedDsnCaptureInput.ParseId(captureId);
        inbox=ProtectedDsnCaptureInput.DirectoryPath(inbox);
        wireFile=ProtectedDsnCaptureInput.FilePath(wireFile);
        ProtectedDsnCaptureInput.RequireSeparateDirectories(inbox,Path.GetDirectoryName(wireFile)!);
        // Only one cooperating producer at a time; the consumer never modifies a
        // ready file's bytes, only atomically renames after successful staging.
        var lockPath=Path.Combine(inbox,".producer.lock");
        if(new FileInfo(lockPath).LinkTarget is not null) throw new InvalidOperationException("Invalid capture producer lock.");
        using var owner=new FileStream(lockPath,new FileStreamOptions
        {Mode=FileMode.OpenOrCreate,Access=FileAccess.ReadWrite,Share=FileShare.None,UnixCreateMode=PrivateFile});
        ProtectedDsnCaptureInput.FilePath(lockPath);
        var wire=ProtectedDsnCaptureInput.Read(wireFile,1,HmacRelayAttestationVerifier.MaximumWireBytes);
        byte[]? package=null;
        try
        {
            var header=Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
                $"RDSNCAP1\n{identity.Instance}\n{identity.QueueId}\n{identity.Generation:N}\n{token:N}\n{(kind==PostfixOutcomeLog.Bounce?"bounce":"defer")}\n{slot}\n{Convert.ToHexString(SHA256.HashData(wire))}\n"));
            package=new byte[header.Length+wire.Length];
            header.CopyTo(package,0); wire.CopyTo(package,header.Length);
            var entries=Scan(inbox);
            var existing=entries.SingleOrDefault(x=>x.Id==captureId);
            if(existing is not null)
            {
                var old=ProtectedDsnCaptureInput.Read(existing.Path,1,MaximumPackage);
                try
                {
                    if(!old.AsSpan().SequenceEqual(package)) throw new InvalidOperationException("Capture identity conflict.");
                    return false;
                }
                finally { CryptographicOperations.ZeroMemory(old); }
            }
            if(entries.Count>=MaximumPackages) throw new InvalidOperationException("Capture inbox full.");
            var temporary=Path.Combine(inbox,captureId+".tmp");
            using(var file=new FileStream(temporary,new FileStreamOptions
            {Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough}))
            {
                file.Write(package);
                file.Flush(flushToDisk:true);
            }
            File.Move(temporary,Path.Combine(inbox,captureId+".ready"),overwrite:false);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wire);
            if(package is not null) CryptographicOperations.ZeroMemory(package);
        }
    }

    // The consumer shares the producer lock through selection, staging and rename.
    // Interrupted .tmp requires explicit operator review; never promoted/deleted.
    public static async Task ProcessOneAsync(string inbox,string ledgerDirectory,string returnPath,
        DsnCollectorPipeline pipeline,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var owner=TryAcquireProducerLock(inbox);
        if(owner is null) return; // cooperating producer is publishing; try next cycle
        var entry=Scan(inbox).Where(x=>!x.Staged).OrderBy(x=>x.Id,StringComparer.Ordinal).FirstOrDefault();
        if(entry is null) return;
        var package=ProtectedDsnCaptureInput.Read(entry.Path,1,MaximumPackage);
        try
        {
            var capture=Parse(package);
            using var ledger=new PostfixGenerationLedger(ledgerDirectory,returnPath);
            var result=await pipeline.StageRetainedOutcomeAsync(ledger,capture.Identity,capture.Token,
                capture.Kind,capture.Slot,package.AsMemory(capture.Offset),ct);
            if(result==DsnSpoolEnqueueResult.Full) return; // preserve ready package and let delivery drain
            if(result is not (DsnSpoolEnqueueResult.Stored or DsnSpoolEnqueueResult.Duplicate))
                throw new InvalidOperationException("Capture staging refused.");
            // Crash before rename leaves ready: the persistent reservation
            // prevents re-attestation on retry while it is outstanding or applied.
            File.Move(entry.Path,Path.Combine(inbox,entry.Id+".staged"),overwrite:false);
        }
        finally { CryptographicOperations.ZeroMemory(package); }
    }

    private static FileStream? TryAcquireProducerLock(string inbox)
    {
        inbox=ProtectedDsnCaptureInput.DirectoryPath(inbox);
        var path=Path.Combine(inbox,".producer.lock");
        if(new FileInfo(path).LinkTarget is not null) throw new InvalidOperationException("Invalid capture producer lock.");
        FileStream owner;
        try { owner=new FileStream(path,new FileStreamOptions
            {Mode=FileMode.OpenOrCreate,Access=FileAccess.ReadWrite,Share=FileShare.None,UnixCreateMode=PrivateFile}); }
        catch(IOException) { return null; }
        try { ProtectedDsnCaptureInput.FilePath(path); return owner; }
        catch { owner.Dispose(); throw; }
    }

    /// <summary>Offline aggregate inspection under producer lock. No evidence
    /// correlation, authentication, acknowledgement inference or source mutation.</summary>
    public static DsnCaptureInboxInventory Inspect(string inbox)
    {
        inbox=ProtectedDsnCaptureInput.DirectoryPath(inbox);
        using var owner=TryAcquireProducerLock(inbox) ??
            throw new InvalidOperationException("Capture inbox owner unavailable.");
        var entries=Scan(inbox,inspect:true);
        long completeBytes=0,temporaryBytes=0;
        foreach(var entry in entries)
        {
            if(entry.Temporary)
            {
                temporaryBytes+=new FileInfo(entry.Path).Length;
                continue;
            }
            var bytes=ProtectedDsnCaptureInput.Read(entry.Path,1,MaximumPackage);
            try { Parse(bytes); completeBytes+=bytes.Length; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return new(entries.Count(x=>!x.Staged && !x.Temporary),entries.Count(x=>x.Staged),
            entries.Count(x=>x.Temporary),completeBytes,temporaryBytes);
    }

    /// <summary>Copy a staged package into separate private archive custody.
    /// Staged is a local reservation state, not acknowledgement of delivery.</summary>
    public static bool ArchiveStaged(string inbox,string archive,string captureId)
    {
        ProtectedDsnCaptureInput.ParseId(captureId);
        inbox=ProtectedDsnCaptureInput.DirectoryPath(inbox);
        archive=ProtectedDsnCaptureInput.DirectoryPath(archive);
        ProtectedDsnCaptureInput.RequireSeparateDirectories(inbox,archive);
        using var owner=TryAcquireProducerLock(inbox) ??
            throw new InvalidOperationException("Capture inbox owner unavailable.");
        var selected=Scan(inbox).SingleOrDefault(x=>x.Id==captureId && x.Staged) ??
            throw new InvalidOperationException("Staged capture required.");
        var package=ProtectedDsnCaptureInput.Read(selected.Path,1,MaximumPackage);
        try
        {
            Parse(package);
            var target=ArchivePath(archive,captureId);
            var temporary=target+".tmp";
            if(Exists(temporary)) throw new InvalidOperationException("Interrupted capture archive publication.");
            if(Exists(target))
            {
                var old=ReadArchive(archive,captureId);
                try
                {
                    if(!old.AsSpan().SequenceEqual(package)) throw new InvalidOperationException("Capture archive conflict.");
                    return false;
                }
                finally { CryptographicOperations.ZeroMemory(old); }
            }
            using(var file=new FileStream(temporary,new FileStreamOptions
            {Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough}))
            {
                file.Write(package);
                file.Flush(flushToDisk:true);
            }
            File.Move(temporary,target,overwrite:false);
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(package); }
    }

    /// <summary>Structural verification independent of the source inbox.
    /// Does not establish custody, relay provenance or delivery acknowledgement.</summary>
    public static int VerifyArchive(string archive,string captureId)
    {
        var bytes=ReadArchive(archive,captureId);
        try { return bytes.Length; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Release only an exact staged inbox copy after independent
    /// archive custody confirmation. Never infer acknowledgement or remove ledger/spool data.</summary>
    public static bool ReleaseArchived(string inbox,string archive,string captureId,bool archiveCustodyConfirmed)
    {
        if(!archiveCustodyConfirmed) throw new ArgumentException("Explicit archive custody confirmation required.");
        ProtectedDsnCaptureInput.ParseId(captureId);
        inbox=ProtectedDsnCaptureInput.DirectoryPath(inbox);
        archive=ProtectedDsnCaptureInput.DirectoryPath(archive);
        ProtectedDsnCaptureInput.RequireSeparateDirectories(inbox,archive);
        using var owner=TryAcquireProducerLock(inbox) ??
            throw new InvalidOperationException("Capture inbox owner unavailable.");
        var selected=Scan(inbox).SingleOrDefault(x=>x.Id==captureId);
        if(selected is not null && !selected.Staged)
            throw new InvalidOperationException("Staged capture required.");
        var archived=ReadArchive(archive,captureId);
        try
        {
            // Absence means there is no inbox copy to remove; it does not prove
            // that a prior release or even a prior publication occurred.
            if(selected is null) return false;
            var package=ProtectedDsnCaptureInput.Read(selected.Path,1,MaximumPackage);
            try
            {
                Parse(package);
                if(!package.AsSpan().SequenceEqual(archived))
                    throw new InvalidOperationException("Capture archive conflict.");
                File.Delete(selected.Path);
                Scan(inbox);
                return true;
            }
            finally { CryptographicOperations.ZeroMemory(package); }
        }
        finally { CryptographicOperations.ZeroMemory(archived); }
    }

    private static string ArchivePath(string archive,string captureId)=>Path.Combine(archive,captureId+".capture");

    private static bool Exists(string path)=>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static byte[] ReadArchive(string archive,string captureId)
    {
        ProtectedDsnCaptureInput.ParseId(captureId);
        archive=ProtectedDsnCaptureInput.DirectoryPath(archive);
        var target=ArchivePath(archive,captureId);
        if(Exists(target+".tmp")) throw new InvalidOperationException("Interrupted capture archive publication.");
        var bytes=ProtectedDsnCaptureInput.Read(target,1,MaximumPackage);
        try
        {
            Parse(bytes);
            if(Exists(target+".tmp")) throw new InvalidOperationException("Interrupted capture archive publication.");
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    private static List<Entry> Scan(string inbox,bool inspect=false)
    {
        var entries=new List<Entry>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var path in Directory.EnumerateFileSystemEntries(inbox))
        {
            var name=Path.GetFileName(path);
            if(name==".producer.lock") { ProtectedDsnCaptureInput.FilePath(path); continue; }
            var parts=name.Split('.');
            if(parts.Length!=2 || (parts[1]!="ready" && parts[1]!="staged" && !(inspect && parts[1]=="tmp")) ||
                entries.Count>=MaximumPackages || !ids.Add(parts[0]))
                throw new InvalidOperationException("Invalid capture inbox state.");
            ProtectedDsnCaptureInput.ParseId(parts[0]);
            ProtectedDsnCaptureInput.FilePath(path);
            var size=new FileInfo(path).Length;
            if(size>MaximumPackage || (size==0 && parts[1]!="tmp"))
                throw new InvalidOperationException("Invalid capture package size.");
            entries.Add(new(parts[0],path,parts[1]=="staged",parts[1]=="tmp"));
        }
        return entries;
    }

    private static Capture Parse(byte[] package)
    {
        var fields=new string[8];
        var offset=0;
        for(var i=0;i<fields.Length;i++)
        {
            var end=Array.IndexOf(package,(byte)'\n',offset);
            if(end<=offset || end>=MaximumHeader) throw new InvalidOperationException("Invalid capture header.");
            var line=package.AsSpan(offset,end-offset);
            foreach(var value in line)
                if(value is <33 or >126) throw new InvalidOperationException("Invalid capture header.");
            fields[i]=Encoding.ASCII.GetString(line);
            offset=end+1;
        }
        if(fields[0]!="RDSNCAP1" || package.Length-offset is <1 or >HmacRelayAttestationVerifier.MaximumWireBytes ||
            fields[7]!=Convert.ToHexString(SHA256.HashData(package.AsSpan(offset))))
            throw new InvalidOperationException("Invalid capture digest.");
        return new(ProtectedDsnCaptureInput.ParseIdentity(fields[1],fields[2],fields[3]),
            ProtectedDsnCaptureInput.ParseId(fields[4]),ProtectedDsnCaptureInput.ParseKind(fields[5]),
            ProtectedDsnCaptureInput.ParseSlot(fields[6]),offset);
    }
}
