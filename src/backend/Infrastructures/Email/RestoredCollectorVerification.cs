using System.Runtime.Versioning;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed record RestoredCollectorInventory(int AppliedReceipts,int RetiredReceipts,
    int OriginalBindings,int OutcomeSnapshots,int RetiredGenerations,int StagedPackages)
{
    public override string ToString()=>"RestoredCollectorInventory [redacted]";
}

/// <summary>Conservative structural gate under independently confirmed maintenance isolation.
/// Inspections acquire their own locks sequentially, not one global snapshot.</summary>
[SupportedOSPlatform("linux")]
public static class RestoredCollectorVerification
{
    public static RestoredCollectorInventory Validate(string spool,string ledger,string inbox,
        string returnPath,bool offlineConfirmed)
    {
        if(!offlineConfirmed) throw new ArgumentException("Explicit maintenance isolation confirmation required.");
        ProtectedDsnCaptureInput.RequireSeparateDirectories(spool,ledger,inbox);
        var packets=DsnCollectorSpool.Inspect(spool);
        if(packets.OutstandingPackets!=0 || packets.HasUncertainState)
            throw new InvalidOperationException("Restored spool requires reconciliation.");
        var evidence=PostfixGenerationLedger.Inspect(ledger,returnPath);
        if(evidence.UncertainFiles.Count!=0 || evidence.LegacyBindings!=0)
            throw new InvalidOperationException("Restored ledger requires reconciliation.");
        var captures=DsnCaptureInbox.Inspect(inbox);
        if(captures.Ready!=0 || captures.Temporary!=0)
            throw new InvalidOperationException("Restored capture inbox requires reconciliation.");
        return new(packets.AppliedReceipts,packets.RetiredReceipts,evidence.OriginalBindings,
            evidence.OutcomeSnapshots,evidence.RetiredGenerations,captures.Staged);
    }
}
