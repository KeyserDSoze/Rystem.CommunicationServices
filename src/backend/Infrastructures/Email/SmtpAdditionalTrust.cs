using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using MailKit.Net.Smtp;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>A further certificate authority for SMTP connections. Only tests can create one; the host name
/// and the whole chain are still verified.</summary>
public sealed class SmtpAdditionalTrust
{
    internal SmtpAdditionalTrust(X509Certificate2 authority) => Authority = authority;
    internal X509Certificate2 Authority { get; }

    internal static void Apply(SmtpClient client, SmtpAdditionalTrust? trust)
    {
        if (trust is null) return;
        // An authority of this kind publishes no revocation list.
        client.CheckCertificateRevocation = false;
        client.ServerCertificateValidationCallback = (_, certificate, _, errors) => Proves(certificate, errors, trust);
    }

    internal static bool Proves(X509Certificate? certificate, SslPolicyErrors errors, SmtpAdditionalTrust? trust)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (trust is null || errors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is not X509Certificate2 leaf)
            return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trust.Authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
