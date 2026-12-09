using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Delivery-only entry point for an operator-provisioned Linux collector.
/// Does not acquire, attest or stage reports. Paths and ancestors must be under
/// exclusive trusted operator/service custody; this is not a hostile filesystem sandbox.</summary>
public static class DsnCollectorDeliveryHost
{
    public static async Task RunAsync(string[] args,CancellationToken ct)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN delivery host requires Linux.");
        ArgumentNullException.ThrowIfNull(args);
        ct.ThrowIfCancellationRequested();
        if(args.Length!=6 ||
            !int.TryParse(args[5],NumberStyles.None,CultureInfo.InvariantCulture,out var seconds) ||
            seconds is <1 or >30)
            throw new ArgumentException("Invalid collector host configuration.");
        var spool=PrivateDirectory(args[2]);
        var socket=PrivateDirectory(args[3]);
        if(string.IsNullOrWhiteSpace(args[4]) || !Path.IsPathFullyQualified(args[4]))
            throw new ArgumentException("Explicit private credential path required.");
        var keyPath=Path.GetFullPath(args[4]);
        var keyDirectory=PrivateDirectory(Path.GetDirectoryName(keyPath) ?? "");
        if(spool==socket || keyDirectory==spool || keyDirectory==socket)
            throw new ArgumentException("Separate collector directories required.");

        var key=ReadKey(keyPath);
        DsnCollectorPipeline pipeline;
        try { pipeline=new(args[0],key,args[1],spool,socket,TimeProvider.System); }
        finally { CryptographicOperations.ZeroMemory(key); }
        using(pipeline)
        {
            await pipeline.RunDeliveryPumpAsync(TimeSpan.FromSeconds(seconds),ct);
        }
    }

    [SupportedOSPlatform("linux")]
    private static string PrivateDirectory(string path)
    {
        if(string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Explicit private directory required.");
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var info=new DirectoryInfo(full);
        if(!info.Exists || info.LinkTarget is not null ||
            File.GetUnixFileMode(full)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute))
            throw new InvalidOperationException("Collector directory must be private and non-symlink.");
        return full;
    }

    [SupportedOSPlatform("linux")]
    private static byte[] ReadKey(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists || info.LinkTarget is not null || info.Length!=32 ||
            File.GetUnixFileMode(path)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite))
            throw new InvalidOperationException("Invalid private collector credential.");
        var key=new byte[32];
        try
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(stream.Length!=key.Length) throw new InvalidOperationException("Invalid private collector credential.");
            stream.ReadExactly(key);
            if(stream.ReadByte()!=-1) throw new InvalidOperationException("Invalid private collector credential.");
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }
}
