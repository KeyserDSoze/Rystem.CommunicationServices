using System.Globalization;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The DKIM signature of a listed provider, over what is read: one author, one addressee and one content
/// type, all signed, and the whole body. Only listed domains are asked of the DNS.</summary>
/// <param name="dns">Null when the listener has no resolver: then nothing is believed, and a report that could count
/// waits.</param>
public sealed class MimeKitFeedbackSignatures(IDnsLookup? dns, TimeProvider time) : IFeedbackSignatureVerifier
{
    private const int MaximumSignatures = 5;

    public async Task<FeedbackSignatureResult> VerifyAsync(Stream message, IReadOnlyList<FeedbackProvider> allowed,
        CancellationToken ct)
    {
        message.Position = 0;
        if (message.Length > ComplaintService.MaximumBytes || !MimeBounds.Fits(message)) return Refused([]);
        message.Position = 0;
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 20;
        MimeMessage parsed;
        try { parsed = await MimeMessage.LoadAsync(options, message, persistent: true, ct); }
        catch (FormatException) { return Refused([]); }
        using (parsed)
        {
            var signatures = parsed.Headers.Where(x => x.Id == HeaderId.DkimSignature).Take(MaximumSignatures)
                .Select(header => (Header: header, Tags: Tags(header.Value))).ToArray();
            var claimed = signatures.Select(x => x.Tags.TryGetValue("d", out var d) ? HostName.Normalize(d) : null)
                .OfType<string>().Distinct().ToArray();
            if (allowed.Count == 0 || Author(options, parsed) is not { } author ||
                Addressee(options, parsed) is not { } addressee) return Refused(claimed);

            var unavailable = false;
            var verifier = dns is null ? null : new DkimVerifier(new DkimDnsKeys(dns));
            // RFC 8301.
            verifier?.Disable(DkimSignatureAlgorithm.RsaSha1);
            foreach (var (header, tags) in signatures)
            {
                if (!tags.TryGetValue("d", out var d) || HostName.Normalize(d) is not { } domain ||
                    !allowed.Any(x => x.Matches(domain, author)) || !Covers(tags)) continue;
                if (verifier is null)
                {
                    unavailable = true;
                    break;
                }
                try
                {
                    if (await verifier.VerifyAsync(parsed, header, ct))
                        return new(FeedbackSignature.Trusted, domain, claimed, addressee);
                }
                catch (DkimKeyUnavailableException) { unavailable = true; }
                catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException
                    or NotSupportedException or CryptoException) { }
            }
            return unavailable ? new(FeedbackSignature.Unavailable, null, claimed) : Refused(claimed);
        }
    }

    private static FeedbackSignatureResult Refused(IReadOnlyList<string> claimed) =>
        new(FeedbackSignature.Untrusted, null, claimed);

    private static Dictionary<string, string> Tags(string value) => value.Split(';').Select(x => x.Split('=', 2))
        .Where(x => x.Length == 2).GroupBy(x => x[0].Trim(), x => x[1].Trim())
        .ToDictionary(x => x.Key, x => x.First());

    // A second author or content type would be read by one program and not covered for another.
    private static string? Author(ParserOptions options, MimeMessage message)
    {
        var from = message.Headers.Where(x => x.Id == HeaderId.From).Take(2).ToArray();
        if (from.Length != 1 || message.Body?.Headers.Count(x => x.Id == HeaderId.ContentType) != 1 ||
            !InternetAddressList.TryParse(options, from[0].RawValue, out var addresses) || addresses.Count != 1 ||
            addresses[0] is not MailboxAddress mailbox) return null;
        return mailbox.Address;
    }

    private static string? Addressee(ParserOptions options, MimeMessage message)
    {
        var to = message.Headers.Where(x => x.Id == HeaderId.To).Take(2).ToArray();
        if (to.Length != 1 || !InternetAddressList.TryParse(options, to[0].RawValue, out var addresses) ||
            addresses.Count != 1 || addresses[0] is not MailboxAddress mailbox) return null;
        return SenderAddress.Normalize(mailbox.Address)?.ToLowerInvariant();
    }

    private bool Covers(Dictionary<string, string> tags)
    {
        // A length tag leaves the rest of the body unsigned.
        if (tags.ContainsKey("l") || !tags.TryGetValue("h", out var fields)) return false;
        var signed = fields.Split(':').Select(x => x.Trim().ToLowerInvariant()).ToArray();
        if (!signed.Contains("from") || !signed.Contains("to") || !signed.Contains("content-type")) return false;
        return !tags.TryGetValue("x", out var expiry) ||
            long.TryParse(expiry, NumberStyles.None, CultureInfo.InvariantCulture, out var until) &&
            until > time.GetUtcNow().ToUnixTimeSeconds();
    }
}
