using System.Runtime.Versioning;
using Rystem.CommunicationServices.Business.Storage;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>Linux private filesystem reference adapter. Operator owns root,
/// ancestors and every writer; not a hostile filesystem sandbox.</summary>
[SupportedOSPlatform("linux")]
public sealed class LocalArtifactStore : ImmutableArtifactStore
{
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory=PrivateFile|UnixFileMode.UserExecute;
    private readonly string root;

    public LocalArtifactStore(string directory)
    {
        if(string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Explicit private storage directory required.");
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        CheckDirectory(root);
    }

    private static void CheckDirectory(string path)
    {
        var info=new DirectoryInfo(path);
        if(!info.Exists || info.LinkTarget is not null || File.GetUnixFileMode(path)!=PrivateDirectory)
            throw new InvalidOperationException("Private artifact directory required.");
    }

    private static void CheckFile(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists || info.LinkTarget is not null || File.GetUnixFileMode(path)!=PrivateFile)
            throw new InvalidOperationException("Private artifact file required.");
    }

    private string Target(ArtifactKey key,bool create)
    {
        CheckDirectory(root);
        var directory=Path.Combine(root,key.TenantId.ToString("N"));
        if(create && !Directory.Exists(directory)) Directory.CreateDirectory(directory,PrivateDirectory);
        CheckDirectory(directory);
        return Path.Combine(directory,key.ObjectId.ToString("N")+".artifact");
    }

    protected override async Task<bool> TryCreateAsync(ArtifactKey key,byte[] encrypted,CancellationToken ct)
    {
        var target=Target(key,true);
        if(File.Exists(target) || new FileInfo(target).LinkTarget is not null)
        {
            CheckFile(target);
            return false;
        }
        var temporary=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        var owned=false;
        try
        {
            using(var file=new FileStream(temporary,new FileStreamOptions
            {
                Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
                UnixCreateMode=PrivateFile,Options=FileOptions.Asynchronous|FileOptions.WriteThrough
            }))
            {
                owned=true;
                await file.WriteAsync(encrypted,ct);
                file.Flush(flushToDisk:true);
            }
            ct.ThrowIfCancellationRequested();
            try { File.Move(temporary,target,overwrite:false); }
            catch(IOException) when(File.Exists(target))
            {
                CheckFile(target);
                return false;
            }
            return true;
        }
        finally
        {
            if(owned && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    protected override async Task<byte[]> ReadCoreAsync(ArtifactKey key,int length,CancellationToken ct)
    {
        var path=Target(key,false);
        CheckFile(path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length!=length) throw new InvalidOperationException("Artifact length mismatch.");
        return await ReadExactAsync(stream,length,ct);
    }
}
