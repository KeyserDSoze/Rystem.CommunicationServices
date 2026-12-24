using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

public sealed class SystemHostResolver : IHostResolver
{
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await System.Net.Dns.GetHostAddressesAsync(host, deadline.Token); }
        catch (Exception ex) when (ex is SocketException or ArgumentException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return [];
        }
    }
}
