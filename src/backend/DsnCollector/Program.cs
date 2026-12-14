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
