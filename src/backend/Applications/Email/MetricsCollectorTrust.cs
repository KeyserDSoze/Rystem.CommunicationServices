using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Optional exclusive private trust anchor for the metrics client, not global process trust.</summary>
public static class MetricsCollectorTrust
{
    public static X509Certificate2? Load(IConfiguration config)
    {
        if(!config.GetValue<bool>("Telemetry:MetricsEnabled")) return null;
        var encoded=config["Telemetry:MetricsCaBase64"];
        if(encoded is null) return null;
        X509Certificate2? root=null;
        try
        {
            if(encoded.Length is <4 or >10924 || encoded.Any(char.IsWhiteSpace))
                throw new InvalidOperationException();
            var bytes=Convert.FromBase64String(encoded);
            if(bytes.Length is <1 or >8192 || Convert.ToBase64String(bytes)!=encoded)
                throw new InvalidOperationException();
            root=X509CertificateLoader.LoadCertificate(bytes);
            // LoadCertificate also accepts PEM; require exactly one canonical DER certificate.
            if(!root.RawData.AsSpan().SequenceEqual(bytes) || root.HasPrivateKey ||
                !root.SubjectName.RawData.AsSpan().SequenceEqual(root.IssuerName.RawData))
                throw new InvalidOperationException();
            var constraints=root.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
            var usage=root.Extensions.OfType<X509KeyUsageExtension>().ToArray();
            if(constraints.Length!=1 || !constraints[0].CertificateAuthority ||
                usage.Length!=1 || !usage[0].KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign) ||
                root.NotBefore.ToUniversalTime()>DateTime.UtcNow ||
                root.NotAfter.ToUniversalTime()<=DateTime.UtcNow.AddDays(7))
                throw new InvalidOperationException();
            return root;
        }
        catch(Exception ex) when(ex is FormatException or CryptographicException or InvalidOperationException or ArgumentException)
        {
            root?.Dispose();
            throw new InvalidOperationException("Private metrics trust anchor refused.");
        }
    }

    public static SslClientAuthenticationOptions Options(X509Certificate2 root)
    {
        var policy=new X509ChainPolicy
        {
            TrustMode=X509ChainTrustMode.CustomRootTrust,
            VerificationFlags=X509VerificationFlags.NoFlag,
            DisableCertificateDownloads=true,
            // Dedicated offline private CA; revocation is handled by explicit trust/leaf rotation.
            RevocationMode=X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(root);
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
        // No validation callback: SslStream still checks the requested DNS hostname.
        return new SslClientAuthenticationOptions
        {
            EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,
            CertificateChainPolicy=policy
        };
    }
}
