using System.Net;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Addresses of a relay host name; empty when it has none or cannot be resolved.</summary>
public interface IHostResolver
{
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct);
}
