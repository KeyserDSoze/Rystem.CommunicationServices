using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rystem.CommunicationServices.Tests;

/// <summary>A certificate authority with an intermediate, for one test, that writes PEM files as an operator would.</summary>
internal sealed class SyntheticAuthority : IDisposable
{
    private readonly RSA rootKey = RSA.Create(2048), issuerKey = RSA.Create(2048);
    public X509Certificate2 Root { get; }
    public X509Certificate2 Intermediate { get; }

    public SyntheticAuthority()
    {
        var now = DateTimeOffset.UtcNow;
        var root = new CertificateRequest("CN=Synthetic root " + Guid.NewGuid().ToString("N"), rootKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Authority(root, 1);
        Root = root.CreateSelfSigned(now.AddDays(-2), now.AddYears(2));
        var issuer = new CertificateRequest("CN=Synthetic issuer " + Guid.NewGuid().ToString("N"), issuerKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Authority(issuer, 0);
        using var signed = issuer.Create(Root, now.AddDays(-2), now.AddYears(1), RandomNumberGenerator.GetBytes(16));
        Intermediate = signed.CopyWithPrivateKey(issuerKey);
    }

    private static void Authority(CertificateRequest request, int depth)
    {
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, depth, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
    }

    /// <summary>A leaf followed by the intermediate, and its key.</summary>
    public (string ChainPem, string KeyPem) Issue(string[] names, DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null, bool serverAuth = true, bool clientAuth = false, bool usage = true,
        bool isAuthority = false, int rsaBits = 2048, ECCurve? curve = null)
    {
        using var rsa = curve is null ? RSA.Create(rsaBits) : null;
        using var ecdsa = curve is { } chosen ? ECDsa.Create(chosen) : null;
        var subject = new X500DistinguishedName("CN=" + (names.Length > 0 ? names[0] : "none"));
        var request = rsa is not null
            ? new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest(subject, ecdsa!, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isAuthority, false, 0, true));
        if (usage)
        {
            var purposes = new OidCollection();
            if (serverAuth) purposes.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            if (clientAuth) purposes.Add(new Oid("1.3.6.1.5.5.7.3.2"));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, false));
        }
        if (names.Length > 0)
        {
            var san = new SubjectAlternativeNameBuilder();
            foreach (var name in names) san.AddDnsName(name);
            request.CertificateExtensions.Add(san.Build());
        }
        var now = DateTimeOffset.UtcNow;
        using var leaf = request.Create(Intermediate.SubjectName,
            X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
            notBefore ?? now.AddDays(-1), notAfter ?? now.AddDays(90), RandomNumberGenerator.GetBytes(16));
        var key = rsa is not null ? rsa.ExportPkcs8PrivateKeyPem() : ecdsa!.ExportPkcs8PrivateKeyPem();
        return (leaf.ExportCertificatePem() + "\n" + Intermediate.ExportCertificatePem() + "\n", key);
    }

    /// <summary>Writes a new pair, key first, as a deployment replacing files would.</summary>
    public (string Certificate, string Key) Write(string folder, string name, params string[] names)
    {
        var (chain, key) = Issue(names.Length == 0 ? [name] : names);
        var (certificate, private_) = (Path.Combine(folder, name + ".crt"), Path.Combine(folder, name + ".key"));
        File.WriteAllText(private_, key);
        File.WriteAllText(certificate, chain);
        return (certificate, private_);
    }

    public void Dispose()
    {
        Root.Dispose();
        Intermediate.Dispose();
        rootKey.Dispose();
        issuerKey.Dispose();
    }
}
