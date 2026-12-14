using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class ApiKeyIngressSource
{
    public const int UnknownBucket = 4096;

    // Fixed cardinality, stable across instances. No raw address is sent to persistence.
    public static int Bucket(IPAddress? peer)
    {
        if (peer is null) return UnknownBucket;
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        var address = peer.GetAddressBytes();
        var length = peer.AddressFamily switch
        {
            AddressFamily.InterNetwork => 4,
            AddressFamily.InterNetworkV6 => 8,
            _ => 0
        };
        if (length==0) return UnknownBucket;
        Span<byte> material = stackalloc byte[9];
        material[0] = (byte)length;
        address.AsSpan(0,length).CopyTo(material[1..]);
        var digest = SHA256.HashData(material[..(length+1)]);
        return (digest[0]<<4) | (digest[1]>>4);
    }
}

public enum ApiKeyIngressStatus { Invalid, Authenticated, Throttled, InsecureTransport, InvalidProxy }
public sealed record ApiKeyIngressResult(ApiKeyIngressStatus Status, AuthenticatedApiKey? Identity = null);

// Invoke before reading the submission body; does not register any route or accept an admin session.
public sealed class ApiKeyIngress(IApiKeyIngressStore admission, ApiKeyAuthenticationService authentication,TrustedPublicProxy? proxy=null)
{
    public async Task<ApiKeyIngressResult> AuthenticateAsync(HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps) return new(ApiKeyIngressStatus.InsecureTransport);
        var peer=http.Connection.RemoteIpAddress;
        if(proxy is not null && !proxy.TryResolve(http,out peer))
            return new(ApiKeyIngressStatus.InvalidProxy);
        if (!await admission.ReserveAsync(ApiKeyIngressSource.Bucket(peer),ct))
            return Throttled(http);
        var values = http.Request.Headers.Authorization;
        var header = values.Count == 1 ? values[0] : null;
        var token = header is { Length: ApiKeyCredential.TokenLength + 7 } &&
            header.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase) ? header[7..] : null;
        var result = await authentication.AuthenticateAsync(token,ct);
        return result.Status switch
        {
            ApiKeyAuthenticationStatus.Success when result.Identity is not null =>
                new(ApiKeyIngressStatus.Authenticated,result.Identity),
            ApiKeyAuthenticationStatus.Throttled => Throttled(http),
            _ => new(ApiKeyIngressStatus.Invalid)
        };
    }

    private static ApiKeyIngressResult Throttled(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "60";
        return new(ApiKeyIngressStatus.Throttled);
    }
}
