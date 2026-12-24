using System.Security.Cryptography;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Security;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Internal cryptographic primitive; callers must separately authorize the sender and current key.</summary>
public sealed class DkimMimeSigner(DkimKeyProtector protector)
{
    private const int MaximumMimeBytes = 10 * 1024 * 1024;
    private static readonly string[] SignedHeaders =
        ["From", "To", "Cc", "Subject", "Date", "Message-Id", "Reply-To", "MIME-Version",
         "Content-Type", "Content-Transfer-Encoding", "Content-Disposition"];

    public byte[] Sign(byte[] mime, DkimProtectedKey key, DkimKeyIdentity expectedIdentity, string expectedFrom)
    {
        ArgumentNullException.ThrowIfNull(mime);
        ArgumentNullException.ThrowIfNull(expectedIdentity);
        if (mime.Length is 0 or > MaximumMimeBytes || !expectedIdentity.IsValid())
            throw new ArgumentException("Invalid MIME input or signing identity.");
        using var input = new MemoryStream(mime, writable: false);
        var message = MimeMessage.Load(input);
        ValidateMessage(message, expectedIdentity, expectedFrom);

        using var rsa = protector.Open(key, expectedIdentity);
        var privateBytes = rsa.ExportPkcs8PrivateKey();
        try
        {
            var signer = new DkimSigner(PrivateKeyFactory.CreateKey(privateBytes), expectedIdentity.DomainName,
                expectedIdentity.Selector, DkimSignatureAlgorithm.RsaSha256)
            {
                HeaderCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed,
                BodyCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed,
                QueryMethod = "dns/txt"
            };
            var options = FormatOptions.Default.Clone();
            options.NewLineFormat = NewLineFormat.Dos;
            options.EnsureNewLine = true;
            message.Prepare(EncodingConstraint.SevenBit);
            signer.Sign(options, message, SignedHeaders);
            using var output = new MemoryStream();
            message.WriteTo(options, output);
            if (output.Length > MaximumMimeBytes)
                throw new ArgumentException("Signed MIME exceeds the configured bound.");
            return output.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(privateBytes); }
    }

    private static void ValidateMessage(MimeMessage message, DkimKeyIdentity expectedIdentity, string expectedFrom)
    {
        // Parsing turns punycode domains back into Unicode; compare the encoded form.
        var address = message.From.Count == 1 && message.From[0] is MailboxAddress from ? from.GetAddress(true) : null;
        if (message.Body is null || message.Headers.Count > 100 ||
            message.Headers.Count(h => h.Id == HeaderId.From) != 1 ||
            !string.Equals(address, expectedFrom, StringComparison.Ordinal) || address is null || !address.Contains('@') ||
            !string.Equals(address[(address.LastIndexOf('@') + 1)..], expectedIdentity.DomainName, StringComparison.OrdinalIgnoreCase) ||
            message.Headers.Any(h => Forbidden(h.Field)) ||
            SignedHeaders.Any(name => message.Headers.Count(h => h.Field.Equals(name, StringComparison.OrdinalIgnoreCase)) > 1))
            throw new ArgumentException("MIME sender or headers do not match the signing contract.");
    }

    private static bool Forbidden(string field) =>
        field.Equals("Bcc", StringComparison.OrdinalIgnoreCase) ||
        field.Equals("Sender", StringComparison.OrdinalIgnoreCase) ||
        field.Equals("DKIM-Signature", StringComparison.OrdinalIgnoreCase) ||
        field.Equals("Return-Path", StringComparison.OrdinalIgnoreCase) ||
        field.Equals("Received", StringComparison.OrdinalIgnoreCase) ||
        field.Equals("Authentication-Results", StringComparison.OrdinalIgnoreCase) ||
        field.StartsWith("Resent-", StringComparison.OrdinalIgnoreCase) ||
        field.StartsWith("ARC-", StringComparison.OrdinalIgnoreCase);
}
