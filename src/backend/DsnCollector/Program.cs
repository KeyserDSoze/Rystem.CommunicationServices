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
