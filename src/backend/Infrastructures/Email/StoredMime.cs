using MimeKit;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>A submitted message as MimeKit signs and sends it: the header parsed and the body one opaque part, so
/// that what leaves is byte for byte what was stored.</summary>
internal sealed class StoredMimeMessage : MimeMessage
{
    public bool EightBit { get; init; }

    // Never re-encoded: that would change what the signature covers.
    public override void Prepare(EncodingConstraint constraint, int maxLineLength = 78) { }
}

internal static class StoredMime
{
    public static FormatOptions Format()
    {
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        format.EnsureNewLine = true;
        return format;
    }

    /// <returns>Null unless the message serializes back to exactly these bytes.</returns>
    public static StoredMimeMessage? Load(byte[] mime)
    {
        var end = mime.AsSpan().IndexOf("\r\n\r\n"u8);
        if (end < 0) return null;
        var start = end + 4;
        StoredMimeMessage? message = null;
        try
        {
            using var header = new MemoryStream(mime, 0, start, writable: false);
            var headers = HeaderList.Load(header);
            message = new StoredMimeMessage { EightBit = mime.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)127) };
            message.Headers.Clear();
            var part = new MimePart();
            part.Headers.Clear();
            foreach (var field in headers)
                (field.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ? part.Headers : message.Headers).Add(field);
            part.Content = new MimeContent(new MemoryStream(mime, start, mime.Length - start, writable: false),
                part.ContentTransferEncoding);
            message.Body = part;
            using var written = new MemoryStream(mime.Length);
            message.WriteTo(Format(), written);
            if (written.GetBuffer().AsSpan(0, (int)written.Length).SequenceEqual(mime)) return message;
        }
        catch (FormatException) { }
        message?.Dispose();
        return null;
    }

    /// <summary>The one author, when the header names exactly one mailbox.</summary>
    public static string? Author(MimeMessage message) =>
        message.Headers.Count(x => x.Id == HeaderId.From) == 1 && message.From.Count == 1 &&
        message.From[0] is MailboxAddress from ? from.GetAddress(true) : null;
}

public sealed class SubmittedMimeReader : ISubmittedMimeReader
{
    public RecipientRoles? Read(byte[] mime, IReadOnlyList<string> recipients)
    {
        using var message = StoredMime.Load(mime);
        if (message is null || StoredMime.Author(message) is null) return null;
        var blind = recipients.ToList();
        string[] Named(InternetAddressList header)
        {
            var named = new List<string>();
            foreach (var mailbox in header.Mailboxes)
            {
                if (SenderAddress.Normalize(mailbox.GetAddress(true)) is not { } address) continue;
                var at = blind.FindIndex(x => string.Equals(x, address, StringComparison.OrdinalIgnoreCase));
                if (at < 0) continue;
                named.Add(blind[at]);
                blind.RemoveAt(at);
            }
            return named.ToArray();
        }
        var to = Named(message.To);
        var cc = Named(message.Cc);
        return new(to, cc, blind);
    }
}
