using System.Runtime.InteropServices;
using Rystem.CommunicationServices.Infrastructures.Email;

if(!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("DSN delivery host requires Linux.");
    return 1;
}

using var stop=new CancellationTokenSource();
try
{
    using var interrupt=PosixSignalRegistration.Create(PosixSignal.SIGINT,context=>
    {
        context.Cancel=true;
        stop.Cancel();
    });
    using var terminate=PosixSignalRegistration.Create(PosixSignal.SIGTERM,context=>
    {
        context.Cancel=true;
        stop.Cancel();
    });
    if(args.Length>0 && args[0]=="inspect-spool")
    {
        if(args.Length!=2) throw new ArgumentException("Explicit private spool required.");
        var inventory=DsnCollectorSpool.Inspect(args[1]);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            outstandingLimit=DsnCollectorSpool.MaximumEntries,
            outstandingPackets=inventory.OutstandingPackets,
            outstandingRemaining=inventory.OutstandingRemaining,
            pendingPackets=inventory.PendingPackets,
            attemptedPendingPackets=inventory.AttemptedPendingPackets,
            quarantinedPackets=inventory.QuarantinedPackets,
            temporaryPackets=inventory.TemporaryPackets,
            retainedPackets=inventory.RetainedPackets,
            legacyPackets=inventory.LegacyPackets,
            packetBytes=inventory.PacketBytes,
            appliedLimit=DsnCollectorSpool.MaximumAppliedReceipts,
            appliedReceipts=inventory.AppliedReceipts,
            appliedRemaining=inventory.AppliedRemaining,
            appliedReceiptBytes=inventory.AppliedReceiptBytes,
            temporaryReceipts=inventory.TemporaryReceipts,
            temporaryReceiptBytes=inventory.TemporaryReceiptBytes,
            committedReceiptOverlaps=inventory.CommittedReceiptOverlaps,
            temporaryReceiptOverlaps=inventory.TemporaryReceiptOverlaps,
            hasUncertainState=inventory.HasUncertainState
        }));
        return 0;
    }
    if(args.Length>0 && args[0]=="recover-applied")
    {
        if(args.Length!=4 || args[3]!="--confirm-applied")
            throw new ArgumentException("Explicit applied acknowledgement confirmation required.");
        var removed=DsnCollectorSpool.RecoverApplied(args[1],args[2],acknowledgementConfirmed:true);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {removed}));
        return 0;
    }
    await DsnCollectorDeliveryHost.RunAsync(args,stop.Token);
    return 0;
}
catch(OperationCanceledException) when(stop.IsCancellationRequested)
{
    return 0;
}
catch(Exception)
{
    // Do not emit exception details, arguments, file paths or sensitive data.
    Console.Error.WriteLine("DSN delivery host failed; review private configuration and spool.");
    return 1;
}
