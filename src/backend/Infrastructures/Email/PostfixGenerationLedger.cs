using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public enum PostfixGenerationRegistration { Stored, AlreadyRegistered, Rejected, Conflict, Full }

/// <summary>Private immutable consistency ledger, not proof of source provenance.
/// The caller independently verifies the original submission before registration.
/// Operator controls the directory, ancestors, ownership and file replacement.
/// No automatic deletion, queue reuse, recovery, signing or source acquisition.</summary>
public sealed class PostfixGenerationLedger : IDisposable
{
    public const int MaximumEntries=256;
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    private readonly string directory;
    private readonly int capacity;
    private readonly PostfixSnapshotEvidence parser;
    private readonly FileStream ownership;
    private readonly object gate=new();
    private bool disposed;

    public PostfixGenerationLedger(string directory,string returnPath,int capacity=MaximumEntries)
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
            ReadAll();
        }
        catch { ownership.Dispose(); throw; }
    }

    public PostfixGenerationRegistration Register(PostfixRecordIdentity identity,Guid token,ReadOnlyMemory<byte> envelope)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            var proposed=Prepare(identity,token,envelope);
            if(proposed is null) return PostfixGenerationRegistration.Rejected;
            var entries=ReadAll();
            if(entries.Contains(proposed)) return PostfixGenerationRegistration.AlreadyRegistered;
            if(entries.Any(x=>Collides(x,proposed))) return PostfixGenerationRegistration.Conflict;
            if(entries.Count>=capacity) return PostfixGenerationRegistration.Full;
            Publish(proposed);
            return PostfixGenerationRegistration.Stored;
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

    private sealed record Binding(PostfixRecordIdentity Identity,Guid Token,string Digest);

    private Binding? Prepare(PostfixRecordIdentity identity,Guid token,ReadOnlyMemory<byte> envelope)
    {
        if(envelope.Length is <1 or >65536) return null;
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

    private static string Encode(Binding binding)=>
        $"1\n{binding.Identity.Instance}\n{binding.Identity.QueueId}\n{binding.Identity.Generation:N}\n{binding.Token:N}\n{binding.Digest}\n";

    private string PathFor(Binding binding)=>Path.Combine(directory,$"{binding.Identity.Generation:N}.binding");

    private void Publish(Binding binding)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path=PathFor(binding);
        var temporary=path+".tmp";
        using(var file=new FileStream(temporary,new FileStreamOptions
        {
            Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
            UnixCreateMode=PrivateFile,Options=FileOptions.WriteThrough
        }))
        {
            file.Write(Encoding.ASCII.GetBytes(Encode(binding)));
            file.Flush(flushToDisk:true);
        }
        // Interrupted publication is retained and blocks reopening. Never silently
        // discard it or publish it without an operator recovery policy.
        File.Move(temporary,path,overwrite:false);
    }

    private List<Binding> ReadAll()
    {
        CheckDirectory();
        var entries=new List<Binding>();
        foreach(var path in Directory.EnumerateFileSystemEntries(directory))
        {
            if(Path.GetFileName(path)==".generation.lock") continue;
            if(entries.Count>=MaximumEntries || !path.EndsWith(".binding",StringComparison.Ordinal))
                throw new InvalidOperationException("Incomplete or unexpected generation ledger state.");
            CheckFile(path);
            string raw;
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                if(file.Length is <1 or >256) throw new InvalidOperationException("Invalid generation binding.");
                var bytes=new byte[(int)file.Length];
                file.ReadExactly(bytes);
                if(file.ReadByte()!=-1 || bytes.Any(b=>b!=10 && (b<32 || b>126)))
                    throw new InvalidOperationException("Invalid generation binding.");
                raw=Encoding.ASCII.GetString(bytes);
            }
            var fields=raw.Split('\n');
            if(fields.Length!=7 || fields[0]!="1" || fields[6]!="" ||
                !Guid.TryParseExact(fields[3],"N",out var generation) ||
                !Guid.TryParseExact(fields[4],"N",out var token) || token==Guid.Empty ||
                fields[5].Length!=64 || fields[5].Any(c=>c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
                throw new InvalidOperationException("Invalid generation binding.");
            var identity=new PostfixRecordIdentity(fields[1],fields[2],generation);
            var binding=new Binding(identity,token,fields[5]);
            if(!PostfixSnapshotEvidence.ValidIdentity(identity) || raw!=Encode(binding) ||
                path!=PathFor(binding) || entries.Any(x=>Collides(x,binding)))
                throw new InvalidOperationException("Conflicting generation ledger state.");
            entries.Add(binding);
        }
        return entries;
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
