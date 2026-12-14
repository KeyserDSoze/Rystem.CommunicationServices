using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>One explicitly configured, ephemeral metrics publisher identity.</summary>
public static class MetricsPublisherCertificate
{
    public static X509Certificate2? Load(IConfiguration config,X509Certificate2? serverRoot)
    {
        if(!config.GetValue<bool>("Telemetry:MetricsEnabled")) return null;
        var encoded=config["Telemetry:ClientPfxBase64"];
        var password=config["Telemetry:ClientPfxPassword"];
        if(encoded is null && password is null) return null;
        byte[]? bytes=null;
        X509Certificate2? certificate=null;
        try
        {
            if(serverRoot is null || encoded is not {Length:>0 and <=21848} ||
                encoded.Any(char.IsWhiteSpace) || password is not {Length:>0 and <=256})
                throw new InvalidOperationException();
            bytes=Convert.FromBase64String(encoded);
            if(bytes.Length is <=0 or >16384 || Convert.ToBase64String(bytes)!=encoded)
                throw new InvalidOperationException();
            certificate=X509CertificateLoader.LoadPkcs12(bytes,password,X509KeyStorageFlags.EphemeralKeySet);
            using var rsa=certificate.GetRSAPrivateKey();
            var basic=certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
            var usage=certificate.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault();
            var eku=certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
            var now=DateTime.UtcNow;
            if(rsa is null || rsa.KeySize<2048 || basic is null || basic.CertificateAuthority ||
                usage is null || !usage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature) ||
                eku is null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(x=>x.Value=="1.3.6.1.5.5.7.3.2") ||
                certificate.NotBefore.ToUniversalTime()>now || certificate.NotAfter.ToUniversalTime()<=now.AddDays(7))
                throw new InvalidOperationException();
            return certificate;
        }
        catch(Exception ex) when(ex is ArgumentException or FormatException or CryptographicException or InvalidOperationException)
        {
            certificate?.Dispose();
            throw new InvalidOperationException("Private metrics publisher certificate refused.");
        }
        finally
        {
            if(bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
