using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rystem.CommunicationServices.Infrastructures.Certificates;

/// <summary>A certificate that may be used, or the bounded reason it may not.</summary>
public sealed record CertificateCheck(X509Certificate2? Leaf, X509Certificate2Collection Intermediates, string? Error);

/// <summary>What a certificate must be before a listener presents it (006-FR-002).</summary>
public static class CertificateValidator
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string P256 = "1.2.840.10045.3.1.7", P384 = "1.3.132.0.34";

    public static CertificateCheck Load(string chainPem, string keyPem, string? password, string hostName,
        DateTimeOffset now)
    {
        var chain = new X509Certificate2Collection();
        try { chain.ImportFromPem(chainPem); }
        catch (CryptographicException) { return Refused("unreadable"); }
        if (chain.Count is 0 or > 8) return Refused("unreadable");

        X509Certificate2 leaf;
        try
        {
            var first = chain[0].ExportCertificatePem();
            leaf = password is null
                ? X509Certificate2.CreateFromPem(first, keyPem)
                : X509Certificate2.CreateFromEncryptedPem(first, keyPem, password);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException) { return Refused("key_mismatch"); }

        var intermediates = new X509Certificate2Collection(chain.Skip(1).ToArray());
        var error = Check(leaf, intermediates, hostName, now);
        if (error is null) return new(leaf, intermediates, null);
        leaf.Dispose();
        return Refused(error);
    }

    private static string? Check(X509Certificate2 leaf, X509Certificate2Collection intermediates, string hostName,
        DateTimeOffset now)
    {
        if (leaf.NotAfter.ToUniversalTime() <= now.UtcDateTime) return "expired";
        if (leaf.NotBefore.ToUniversalTime() > now.UtcDateTime) return "not_yet_valid";
        // Exact names only: no wildcard stands for a host.
        if (!leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(x => x.EnumerateDnsNames())
                .Contains(hostName, StringComparer.OrdinalIgnoreCase))
            return "name_mismatch";
        if (!leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                .Any(x => x.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == ServerAuthentication)))
            return "usage";
        if (leaf.Extensions.OfType<X509BasicConstraintsExtension>().Any(x => x.CertificateAuthority)) return "is_ca";
        using (var rsa = leaf.GetRSAPublicKey())
        using (var ecdsa = leaf.GetECDsaPublicKey())
        {
            var strong = rsa is not null ? rsa.KeySize >= 2048
                : ecdsa is not null && ecdsa.ExportParameters(false).Curve.Oid.Value is P256 or P384;
            if (!strong) return "weak_key";
        }
        return intermediates.Count == 0 || Chains(leaf, intermediates) ? null : "broken_chain";
    }

    // Each certificate of the file signed the one before it. The root is the client's business.
    private static bool Chains(X509Certificate2 leaf, X509Certificate2Collection intermediates)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        chain.ChainPolicy.ExtraStore.AddRange(intermediates);
        return chain.Build(leaf) && chain.ChainElements.Count > intermediates.Count &&
            intermediates.Select((x, i) => chain.ChainElements[i + 1].Certificate.RawData.AsSpan().SequenceEqual(x.RawData))
                .All(x => x);
    }

    private static CertificateCheck Refused(string error) => new(null, [], error);
}
