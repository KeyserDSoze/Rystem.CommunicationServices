using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Operator-owned capture input only. These structural checks are not
/// source authentication or a hostile filesystem sandbox. Protect all ancestors.</summary>
[SupportedOSPlatform("linux")]
public static class ProtectedDsnCaptureInput
{
    public const int MaximumSnapshotBytes=64*1024;
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory=PrivateFile|UnixFileMode.UserExecute;

    public static string DirectoryPath(string path)
    {
        if(string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Explicit private directory required.");
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var info=new DirectoryInfo(full);
        if(!info.Exists || info.LinkTarget is not null || File.GetUnixFileMode(full)!=PrivateDirectory)
            throw new InvalidOperationException("Private capture directory required.");
        return full;
    }

    public static string FilePath(string path)
    {
        if(string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Explicit private file required.");
        var full=Path.GetFullPath(path);
        DirectoryPath(Path.GetDirectoryName(full) ?? "");
        var info=new FileInfo(full);
        if(!info.Exists || info.LinkTarget is not null || File.GetUnixFileMode(full)!=PrivateFile)
            throw new InvalidOperationException("Private capture file required.");
        return full;
    }

    public static void RequireSeparateDirectories(params string[] directories)
    {
        var normalized=directories.Select(DirectoryPath).ToArray();
        for(var i=0;i<normalized.Length;i++)
            for(var j=i+1;j<normalized.Length;j++)
                if(normalized[i]==normalized[j] || Nested(normalized[i],normalized[j]) ||
                    Nested(normalized[j],normalized[i]))
                    throw new ArgumentException("Separate nonnested private directories required.");
    }

    private static bool Nested(string parent,string child)=>
        child.StartsWith(Path.EndsInDirectorySeparator(parent)?parent:parent+Path.DirectorySeparatorChar,StringComparison.Ordinal);

    public static byte[] Read(string path,int minimum,int maximum)
    {
        if(minimum<1 || maximum<minimum || maximum>HmacRelayAttestationVerifier.MaximumWireBytes+512)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        path=FilePath(path);
        byte[]? bytes=null;
        try
        {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
            if(file.Length<minimum || file.Length>maximum)
                throw new InvalidOperationException("Invalid private capture length.");
            bytes=new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if(file.ReadByte()!=-1) throw new InvalidOperationException("Invalid private capture length.");
            return bytes;
        }
        catch
        {
            if(bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    public static Guid ParseId(string value)
    {
        if(!Guid.TryParseExact(value,"N",out var id) || id==Guid.Empty || id.ToString("N")!=value)
            throw new ArgumentException("Invalid capture identity.");
        return id;
    }

    public static PostfixRecordIdentity ParseIdentity(string instance,string queue,string generation)
    {
        var identity=new PostfixRecordIdentity(instance,queue,ParseId(generation));
        if(!PostfixSnapshotEvidence.ValidIdentity(identity)) throw new ArgumentException("Invalid capture identity.");
        return identity;
    }

    public static PostfixOutcomeLog ParseKind(string value)=>value switch
    {
        "bounce"=>PostfixOutcomeLog.Bounce,
        "defer"=>PostfixOutcomeLog.Defer,
        _=>throw new ArgumentException("Invalid capture kind.")
    };

    public static int ParseSlot(string value)=>value switch
    {
        "0"=>0,"1"=>1,"2"=>2,
        _=>throw new ArgumentException("Invalid capture slot.")
    };
}
