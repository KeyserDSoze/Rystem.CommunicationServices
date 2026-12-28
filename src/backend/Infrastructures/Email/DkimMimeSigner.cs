using System.Security.Cryptography;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Security;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Internal cryptographic primitive; callers must separately authorize the sender and current key.</summary>
public sealed class DkimMimeSigner(DkimKeyProtector protector)
{
    private const int MaximumMimeBytes = 10 * 1024 * 1024;
    private static readonly string[] SignedHeaders =
        ["From", "To", "Cc", "Subject", "Date", "Message-Id", "Reply-To", "MIME-Version",
         "Content-Type", "Content-Transfer-Encoding", "Content-Disposition", "List-Unsubscribe", "List-Unsubscribe-Post"];

    public byte[] Sign(byte[] mime, DkimProtectedKey key, DkimKeyIdentity expectedIdentity, string expectedFrom)
    {
        ArgumentNullException.ThrowIfNull(mime);
        ArgumentNullException.ThrowIfNull(expectedIdentity);
        if (mime.Length is 0 or > MaximumMimeBytes || !expectedIdentity.IsValid())
            throw new ArgumentException("Invalid MIME input or signing identity.");
        using var input = new MemoryStream(mime, writable: false);
        var message = MimeMessage.Load(input);
        ValidateMessage(message, expectedIdentity, expectedFrom);
        return Sign(message, key, expectedIdentity, () => message.Prepare(EncodingConstraint.SevenBit), MaximumMimeBytes);
    }

    /// <summary>A submitted message is signed as it is stored: the signature is put before its exact bytes.</summary>
    public byte[] SignStored(byte[] mime, DkimProtectedKey key, DkimKeyIdentity expectedIdentity, string expectedFrom)
    {
        ArgumentNullException.ThrowIfNull(mime);
        ArgumentNullException.ThrowIfNull(expectedIdentity);
        if (mime.Length is 0 or > OutboundEmail.MaximumStoredMimeBytes || !expectedIdentity.IsValid())
            throw new ArgumentException("Invalid MIME input or signing identity.");
        using var message = StoredMime.Load(mime) ?? throw new ArgumentException("The stored MIME cannot be sent as it is.");
        var author = StoredMime.Author(message);
        if (author is null || !string.Equals(author, expectedFrom, StringComparison.OrdinalIgnoreCase) ||
            !author.EndsWith("@" + expectedIdentity.DomainName, StringComparison.OrdinalIgnoreCase) ||
            message.Headers.Any(h => Forbidden(h.Field)))
            throw new ArgumentException("MIME sender or headers do not match the signing contract.");
        var signed = Sign(message, key, expectedIdentity, () => { }, OutboundEmail.MaximumStoredMimeBytes);
        if (!signed.AsSpan().EndsWith(mime)) throw new ArgumentException("Signing changed the stored MIME.");
        return signed;
    }

    /// <summary>A composed message with attachments is parsed where it is in the spool, signed, and written into the
    /// spool again, so that it is never held whole (001-FR-015).</summary>
    public async Task<IOutboundMime> SignSpooledAsync(Stream mime, OutboundSpool spool, DkimProtectedKey key,
        DkimKeyIdentity expectedIdentity, string expectedFrom, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mime);
        ArgumentNullException.ThrowIfNull(spool);
        ArgumentNullException.ThrowIfNull(expectedIdentity);
        if (mime.Length is 0 or > OutboundEmail.MaximumAttachmentMimeBytes || !expectedIdentity.IsValid())
            throw new ArgumentException("Invalid MIME input or signing identity.");
        using var message = await MimeMessage.LoadAsync(mime, persistent: true, ct);
        ValidateMessage(message, expectedIdentity, expectedFrom);
        AddSignature(message, key, expectedIdentity, () => message.Prepare(EncodingConstraint.SevenBit));
        return await spool.WriteAsync((target, token) => message.WriteToAsync(StoredMime.Format(), target, token),
            OutboundEmail.MaximumAttachmentMimeBytes, ct);
    }

    private byte[] Sign(MimeMessage message, DkimProtectedKey key, DkimKeyIdentity expectedIdentity, Action prepare, int maximum)
    {
        AddSignature(message, key, expectedIdentity, prepare);
        using var output = new MemoryStream();
        message.WriteTo(StoredMime.Format(), output);
        if (output.Length > maximum)
            throw new ArgumentException("Signed MIME exceeds the configured bound.");
        return output.ToArray();
    }

    private void AddSignature(MimeMessage message, DkimProtectedKey key, DkimKeyIdentity expectedIdentity, Action prepare)
    {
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
            prepare();
            signer.Sign(StoredMime.Format(), message, SignedHeaders);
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
