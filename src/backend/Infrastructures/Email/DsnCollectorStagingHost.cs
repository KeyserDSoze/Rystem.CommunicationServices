using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Explicit offline staging of a protected report against retained local
/// evidence. Operator establishes independent source provenance before invocation.
/// Never connects to the delivery socket or obtains evidence from the report.</summary>
[SupportedOSPlatform("linux")]
public static class DsnCollectorStagingHost
{
    public static async Task<DsnSpoolEnqueueResult> StageAsync(string[] args,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ct.ThrowIfCancellationRequested();
        // Includes command name; there are no optional or implicit selectors.
        if(args.Length!=15 || args[0]!="stage-retained" || args[14]!="--confirm-provenance")
            throw new ArgumentException("Explicit retained staging configuration required.");
        var spool=ProtectedDsnCaptureInput.DirectoryPath(args[3]);
        var socket=ProtectedDsnCaptureInput.DirectoryPath(args[4]);
        var keyPath=ProtectedDsnCaptureInput.FilePath(args[5]);
        var ledgerPath=ProtectedDsnCaptureInput.DirectoryPath(args[6]);
        var identity=ProtectedDsnCaptureInput.ParseIdentity(args[7],args[8],args[9]);
        var token=ProtectedDsnCaptureInput.ParseId(args[10]);
        var kind=ProtectedDsnCaptureInput.ParseKind(args[11]);
        var slot=ProtectedDsnCaptureInput.ParseSlot(args[12]);
        var wirePath=ProtectedDsnCaptureInput.FilePath(args[13]);
        ProtectedDsnCaptureInput.RequireSeparateDirectories(spool,socket,ledgerPath,
            Path.GetDirectoryName(keyPath)!,Path.GetDirectoryName(wirePath)!);
        var wire=ProtectedDsnCaptureInput.Read(wirePath,1,HmacRelayAttestationVerifier.MaximumWireBytes);
        byte[]? key=null;
        try
        {
            key=ProtectedDsnCaptureInput.Read(keyPath,32,32);
            ct.ThrowIfCancellationRequested();
            using var ledger=new PostfixGenerationLedger(ledgerPath,args[2]);
            using var pipeline=new DsnCollectorPipeline(args[1],key,args[2],spool,socket,TimeProvider.System);
            return await pipeline.StageRetainedOutcomeAsync(ledger,identity,token,kind,slot,wire,ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wire);
            if(key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
