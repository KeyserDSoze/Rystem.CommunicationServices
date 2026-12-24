using System.Net;
using Rystem.CommunicationServices.Applications.Email;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>The direct peer, or the address set by the one configured admin proxy, which overwrites the header.</summary>
public sealed class AdminClientAddress(IConfiguration configuration)
{
    private readonly TrustedPublicProxy? proxy =
        configuration["Administration:TrustedProxyAddress"] is { Length: > 0 } value ? new TrustedPublicProxy(value) : null;

    public bool TryResolve(HttpContext http, out IPAddress? client)
    {
        client = http.Connection.RemoteIpAddress;
        return proxy is null || proxy.TryResolve(http, out client);
    }
}
