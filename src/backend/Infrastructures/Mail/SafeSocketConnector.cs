using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

public enum DestinationFailure { Dns, Address, Connect, Refused }

public sealed class DestinationException(DestinationFailure failure) : Exception("The relay destination could not be used.")
{
    public DestinationFailure Failure { get; } = failure;
}

/// <summary>Resolves a relay name once, checks every address and connects to one of the checked addresses, so a
/// name that changes between the check and the connection cannot redirect it.</summary>
public sealed class SafeSocketConnector(IHostResolver resolver)
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public async Task<Socket> ConnectAsync(string host, int port, bool allowPrivate, CancellationToken ct,
        RefusedDestinations? refused = null)
    {
        IReadOnlyList<IPAddress> addresses = IPAddress.TryParse(host, out var literal)
            ? [literal] : await resolver.ResolveAsync(host, ct);
        if (addresses.Count == 0) throw new DestinationException(DestinationFailure.Dns);
        if (!allowPrivate && !addresses.All(PublicAddressPolicy.IsPublic))
            throw new DestinationException(DestinationFailure.Address);
        if (refused is not null && await refused.AnyAsync(addresses, ct))
            throw new DestinationException(DestinationFailure.Refused);
        foreach (var address in addresses.Take(4))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(AttemptTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, port), deadline.Token);
                return socket;
            }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new DestinationException(DestinationFailure.Connect);
    }
}
