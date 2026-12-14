using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Rystem.CommunicationServices.Infrastructures.Email;

[SupportedOSPlatform("linux")]
public static class DsnCaptureInboxHost
{
    public static async Task RunAsync(string[] args,CancellationToken ct)
    {
        // Explicit opt-in; legacy six-argument delivery-only host unchanged.
        if(args.Length!=10 || args[9]!="--trust-protected-producer" ||
            !int.TryParse(args[8],NumberStyles.None,CultureInfo.InvariantCulture,out var seconds) ||
            seconds is <1 or >30)
            throw new ArgumentException("Explicit private inbox configuration required.");
        var spool=ProtectedDsnCaptureInput.DirectoryPath(args[3]);
        var socket=ProtectedDsnCaptureInput.DirectoryPath(args[4]);
        var keyFile=ProtectedDsnCaptureInput.FilePath(args[5]);
        var ledger=ProtectedDsnCaptureInput.DirectoryPath(args[6]);
        var inbox=ProtectedDsnCaptureInput.DirectoryPath(args[7]);
        ProtectedDsnCaptureInput.RequireSeparateDirectories(spool,socket,ledger,inbox,Path.GetDirectoryName(keyFile)!);
        var key=ProtectedDsnCaptureInput.Read(keyFile,32,32);
        DsnCollectorPipeline pipeline;
        try { pipeline=new(args[1],key,args[2],spool,socket,TimeProvider.System); }
        finally { CryptographicOperations.ZeroMemory(key); }
        using(pipeline)
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                await DsnCaptureInbox.ProcessOneAsync(inbox,ledger,args[2],pipeline,ct);
                await pipeline.RunOneAsync(ct);
                await Task.Delay(TimeSpan.FromSeconds(seconds),ct);
            }
        }
    }
}
