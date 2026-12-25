using System.Net;
using System.Security.Cryptography;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Auth;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>SPF, DKIM (MimeKit) and DMARC against the shared DNS port. A message too complex to parse safely keeps
/// its top header and SPF, and its signatures count for nothing.</summary>
public sealed class MimeKitSenderAuthentication(IDnsLookup dns, DomainAdmissionPolicy domains) : ISenderAuthentication
{
    private const int MaximumSignatures = 5;
    private static readonly string[] Runnable =
    [
        ".exe", ".scr", ".com", ".pif", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".ps1", ".msi",
        ".msp", ".jar", ".hta", ".cpl", ".lnk", ".reg", ".iso", ".img", ".vhd", ".apk", ".dll"
    ];

    public async Task<SenderVerdicts> VerifyAsync(Stream message, IPAddress client, string greeting, string sender,
        CancellationToken ct)
    {
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 20;
        using var parsed = await ParseAsync(options, message, ct);
        HeaderList headers;
        if (parsed is not null) headers = parsed.Headers;
        else
        {
            message.Position = 0;
            try { headers = await HeaderList.LoadAsync(options, message, ct); }
            catch (FormatException) { headers = []; }
        }

        var (fromAddress, fromDomain) = Author(options, headers);
        var (spf, spfDomain) = await SenderPolicyAsync(client, greeting, sender, ct);
        var signatures = parsed is null ? default : await SignaturesAsync(parsed, ct);
        var passed = signatures.Passed ?? [];
        var (outcome, requested, unknown) = fromDomain is null ? (DmarcOutcome.None, DmarcPolicy.None, false)
            : await PolicyAsync(fromDomain, spf == SpfVerdict.Pass ? spfDomain : null, passed, ct);
        var temporary = unknown || outcome == DmarcOutcome.Fail && requested != DmarcPolicy.None &&
            (spf == SpfVerdict.TemporaryError || signatures.KeyUnavailable);
        var reverse = await dns.LookupAsync(ReverseDnsName.For(client), DnsRecordType.Ptr, ct);
        return new(fromDomain, fromAddress, spf, spfDomain, passed, signatures.Failed, outcome, requested, temporary,
            parsed?.Body is { } body && Risky(body), reverse.Status is DnsLookupStatus.NoData or DnsLookupStatus.NxDomain);
    }

    private static async Task<MimeMessage?> ParseAsync(ParserOptions options, Stream message, CancellationToken ct)
    {
        message.Position = 0;
        if (!MimeBounds.Fits(message)) return null;
        message.Position = 0;
        try { return await MimeMessage.LoadAsync(options, message, persistent: true, ct); }
        catch (FormatException) { return null; }
    }

    private static (string? Address, string? Domain) Author(ParserOptions options, HeaderList headers)
    {
        var from = headers.Where(x => x.Id == HeaderId.From).Take(2).ToArray();
        if (from.Length != 1 || !InternetAddressList.TryParse(options, from[0].RawValue, out var addresses) ||
            addresses.Count != 1 || addresses[0] is not MailboxAddress mailbox) return (null, null);
        var at = mailbox.Address.LastIndexOf('@');
        return at > 0 && HostName.Normalize(mailbox.Address[(at + 1)..]) is { } domain ? (mailbox.Address, domain) : (null, null);
    }

    private async Task<(SpfVerdict, string?)> SenderPolicyAsync(IPAddress client, string greeting, string sender,
        CancellationToken ct)
    {
        // The null sender is checked by the name the client gave (RFC 7208 2.4).
        var identity = sender.Length == 0 ? "postmaster@" + greeting : sender;
        if (HostName.Normalize(identity[(identity.LastIndexOf('@') + 1)..]) is not { } domain) return (SpfVerdict.None, null);
        if (client.IsIPv4MappedToIPv6) client = client.MapToIPv4();
        var verdict = await SpfAuthorization.EvaluateReceivedAsync(new(client, greeting, identity, domain),
            async (name, type, token) =>
            {
                var found = await dns.LookupAsync(name, type, token);
                return found.Status == DnsLookupStatus.Unavailable ? null : found.Answers.Select(x => x.Value).ToArray();
            }, ct);
        return (verdict, domain);
    }

    private async Task<(IReadOnlyList<string> Passed, bool Failed, bool KeyUnavailable)> SignaturesAsync(MimeMessage message,
        CancellationToken ct)
    {
        var passed = new List<string>();
        var failed = false;
        var unavailable = false;
        var verifier = new DkimVerifier(new Keys(dns));
        // RFC 8301.
        verifier.Disable(DkimSignatureAlgorithm.RsaSha1);
        foreach (var header in message.Headers.Where(x => x.Id == HeaderId.DkimSignature).Take(MaximumSignatures).ToArray())
        {
            var tags = header.Value.Split(';').Select(x => x.Split('=', 2)).Where(x => x.Length == 2)
                .GroupBy(x => x[0].Trim(), x => x[1].Trim()).ToDictionary(x => x.Key, x => x.First());
            // A length tag leaves the rest of the body unsigned: such a signature proves nothing here.
            if (tags.ContainsKey("l") || !tags.TryGetValue("d", out var d) || HostName.Normalize(d) is not { } domain) continue;
            try
            {
                if (await verifier.VerifyAsync(message, header, ct))
                {
                    if (!passed.Contains(domain)) passed.Add(domain);
                }
                else failed = true;
            }
            catch (KeyUnavailableException) { unavailable = true; }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException
                or NotSupportedException or CryptoException)
            {
                failed = true;
            }
        }
        return (passed, failed, unavailable);
    }

    private async Task<(DmarcOutcome, DmarcPolicy, bool Unknown)> PolicyAsync(string from, string? spfDomain,
        IReadOnlyList<string> signed, CancellationToken ct)
    {
        var organization = domains.RegistrableDomain(from);
        var (record, unknown) = await RecordAsync(from, ct);
        var subdomain = false;
        if (record is null && !unknown && organization != from)
        {
            (record, unknown) = await RecordAsync(organization, ct);
            subdomain = true;
        }
        if (record is null) return (DmarcOutcome.None, DmarcPolicy.None, unknown);
        var result = DmarcEvaluation.Evaluate(record, from, subdomain, spfDomain, signed, domains.RegistrableDomain,
            RandomNumberGenerator.GetInt32(100));
        return (result.Outcome, result.Applied, false);
    }

    private async Task<(DmarcRecord?, bool Unavailable)> RecordAsync(string domain, CancellationToken ct)
    {
        var found = await dns.LookupAsync("_dmarc." + domain, DnsRecordType.Txt, ct);
        if (found.Status == DnsLookupStatus.Unavailable) return (null, true);
        var records = found.Answers.Select(x => DmarcRecord.Parse(x.Value)).OfType<DmarcRecord>().Take(2).ToArray();
        return (records.Length == 1 ? records[0] : null, false);
    }

    private static bool Risky(MimeEntity entity)
    {
        if (entity is Multipart multipart) return multipart.Any(Risky);
        if (entity is MessagePart attached) return attached.Message?.Body is { } inner && Risky(inner);
        var name = (entity as MimePart)?.FileName?.TrimEnd(' ', '.');
        return name is not null && Runnable.Any(x => name.EndsWith(x, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class KeyUnavailableException : Exception;

    private sealed class Keys(IDnsLookup dns) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector,
            CancellationToken cancellationToken = default) =>
            LocatePublicKeyAsync(methods, domain, selector, cancellationToken).GetAwaiter().GetResult();

        public override async Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector,
            CancellationToken cancellationToken = default)
        {
            var found = await dns.LookupAsync(selector + "._domainkey." + domain, DnsRecordType.Txt, cancellationToken);
            if (found.Status == DnsLookupStatus.Unavailable) throw new KeyUnavailableException();
            return GetPublicKey(found.Answers.Select(x => x.Value).FirstOrDefault(x => x.Contains("p=", StringComparison.Ordinal))
                ?? throw new FormatException("No key."));
        }
    }
}
