using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Acceptance-only proxy boundary. Never rewrites request scheme or peer identity.</summary>
public sealed class ProxyCheckConfiguration
{
    private readonly string host;
    private readonly HashSet<IPAddress> peers;

    private ProxyCheckConfiguration(string host,HashSet<IPAddress> peers)
    {
        this.host=host;
        this.peers=peers;
    }

    private static bool PrivateIPv4(string value,out IPAddress? address)
    {
        address=null;
        if(!IPAddress.TryParse(value,out var parsed) || parsed.AddressFamily!=AddressFamily.InterNetwork ||
            parsed.ToString()!=value) return false;
        var bytes=parsed.GetAddressBytes();
        if(!(bytes[0]==10 || (bytes[0]==172 && bytes[1] is >=16 and <=31) ||
            (bytes[0]==192 && bytes[1]==168))) return false;
        address=parsed;
        return true;
    }

    public static ProxyCheckConfiguration Parse(IConfiguration config)
    {
        var host=config["HostRuntime:ProxyHost"];
        var addresses=config["HostRuntime:ProxyPeers"]?.Split(',');
        if(host is null || host.Length>253 ||
            !Regex.IsMatch(host,@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)?\.azurewebsites\.net\z") ||
            host.Split('.').Any(x=>x is "scm" or "privatelink") ||
            addresses is not {Length:>=1 and <=8} ||
            config.GetValue<bool>("ForwardedHeaders_Enabled") ||
            !string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED") ?? "false","false",StringComparison.OrdinalIgnoreCase) ||
            config.GetSection("ConnectionStrings").GetChildren().Any() ||
            config.GetSection("DatabaseAuthentication:ManagedIdentityClientIds").GetChildren().Any() ||
            config["DatabaseAuthentication:Mode"] is not null ||
            config["ArtifactStorage:Mode"] is not (null or "Disabled"))
            throw new InvalidOperationException("Explicit isolated proxy acceptance configuration required.");
        var peers=new HashSet<IPAddress>();
        foreach(var value in addresses)
        {
            if(!PrivateIPv4(value,out var address) || !peers.Add(address!))
                throw new InvalidOperationException("Explicit private proxy peers required.");
        }
        return new(host,peers);
    }

    public bool Matches(HttpContext http)
    {
        var peer=http.Connection.RemoteIpAddress;
        if(peer is null || !peers.Contains(peer.IsIPv4MappedToIPv6?peer.MapToIPv4():peer) ||
            http.Request.Scheme!="http" ||
            !string.Equals(http.Request.Host.Host,host,StringComparison.OrdinalIgnoreCase) ||
            http.Request.Host.Port is not (null or 443))
            return false;
        var proto=http.Request.Headers["X-Forwarded-Proto"];
        return proto.Count==1 && proto[0]=="https";
    }

    public IResult Check(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        if(!Matches(http))
            return Results.Json(new {ready=false},statusCode:StatusCodes.Status400BadRequest);
        return Results.Ok(new {ready=true,proxyTransportVerified=true});
    }
}
