using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Optional direct Kestrel TLS. No forwarded scheme or peer identity trust.</summary>
public static class PrivateBackendTls
{
    public const int Port=8443;
    private const int MaximumPfxBytes=16384;

    public static X509Certificate2? Configure(WebApplicationBuilder builder)
    {
        var config=builder.Configuration;
        var mode=config["BackendTls:Mode"];
        if(mode is null or "Default") return null;
        // Only the public mail settings process serves TLS without the administration.
        if(mode!="ExplicitPfx" || !config.GetValue("Administration:Enabled",true) && config["HostRuntime:Profile"]!="MailUser" ||
            config.GetValue<bool>("Administration:AllowDevelopmentDefaults") ||
            !string.IsNullOrEmpty(config["urls"]) ||
            config.GetSection("Kestrel:Endpoints").GetChildren().Any() ||
            config.GetSection("Kestrel:Certificates").GetChildren().Any())
            throw new InvalidOperationException("Explicit backend TLS configuration conflicts with another listener or mode.");
        var certificate=Load(config);
        builder.WebHost.ConfigureKestrel(options=>
            options.ListenAnyIP(Port,listener=>
            {
                listener.Protocols=HttpProtocols.Http1;
                listener.UseHttps(https=>
                {
                    https.ServerCertificate=certificate;
                    https.SslProtocols=SslProtocols.Tls12|SslProtocols.Tls13;
                });
            }));
        return certificate;
    }

    public static X509Certificate2 Load(IConfiguration config)
    {
        byte[]? pfx=null;
        X509Certificate2? certificate=null;
        try
        {
            var host=config["BackendTls:Host"];
            var value=config["BackendTls:PfxBase64"];
            var password=config["BackendTls:Password"];
            if(host is null || host.Length>253 || !host.Contains('.') ||
                host.Split('.').Any(label=>!Regex.IsMatch(label,@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")) ||
                value is not {Length:>0 and <=21848} || value.Any(char.IsWhiteSpace) ||
                password is not {Length:>0 and <=256})
                throw new InvalidOperationException();
            pfx=Convert.FromBase64String(value);
            if(pfx.Length is <=0 or >MaximumPfxBytes || Convert.ToBase64String(pfx)!=value)
                throw new InvalidOperationException();
            certificate=X509CertificateLoader.LoadPkcs12(pfx,password,X509KeyStorageFlags.EphemeralKeySet);
            using var rsa=certificate.GetRSAPrivateKey();
            var now=DateTime.UtcNow;
            var eku=certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
            var basic=certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
            if(rsa is null || rsa.KeySize<2048 || basic is null || basic.CertificateAuthority ||
                eku is null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(oid=>oid.Value=="1.3.6.1.5.5.7.3.1") ||
                certificate.NotBefore.ToUniversalTime()>now || certificate.NotAfter.ToUniversalTime()<=now.AddDays(7) ||
                !certificate.MatchesHostname(host,allowWildcards:false,allowCommonName:false))
                throw new InvalidOperationException();
            return certificate;
        }
        catch(Exception ex) when(ex is ArgumentException or FormatException or CryptographicException or InvalidOperationException)
        {
            certificate?.Dispose();
            throw new InvalidOperationException("Invalid backend TLS certificate configuration.");
        }
        finally
        {
            if(pfx is not null) CryptographicOperations.ZeroMemory(pfx);
        }
    }
}
