using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

internal sealed class DkimKeyUnavailableException : Exception;

/// <summary>The public keys of DKIM signatures, from the shared DNS port.</summary>
internal sealed class DkimDnsKeys(IDnsLookup dns) : DkimPublicKeyLocatorBase
{
    public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector,
        CancellationToken cancellationToken = default) =>
        LocatePublicKeyAsync(methods, domain, selector, cancellationToken).GetAwaiter().GetResult();

    public override async Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector,
        CancellationToken cancellationToken = default)
    {
        var found = await dns.LookupAsync(selector + "._domainkey." + domain, DnsRecordType.Txt, cancellationToken);
        if (found.Status == DnsLookupStatus.Unavailable) throw new DkimKeyUnavailableException();
        return GetPublicKey(found.Answers.Select(x => x.Value).FirstOrDefault(x => x.Contains("p=", StringComparison.Ordinal))
            ?? throw new FormatException("No key."));
    }
}
