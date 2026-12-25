using System.Text;
using System.Text.Json.Nodes;
using MimeKit;
using MimeKit.Text;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>What the mailbox store keeps next to the encrypted message so that listing and search never open it
/// (008-FR-022). A message too complex to parse safely is opaque: only its top header is read.</summary>
public sealed record MailMetadata(DateTimeOffset? SentAt, string? MessageId, string? Subject, string? Sender,
    string? Recipients, byte[] Headers, string? Structure, string Body, IReadOnlyList<string> FileNames, bool Opaque)
{
    private const int MaximumHeaderBytes = 64 * 1024, MaximumBodyBytes = 256 * 1024, MaximumPartBytes = 512 * 1024;
    private const int MaximumSubject = 1000, MaximumAddresses = 4000, MaximumFileNames = 100;

    public override string ToString() => "MailMetadata [redacted]";

    /// <summary>The jsonb argument of rystem_mail_add.</summary>
    public string ToJson() => new JsonObject
    {
        ["sentAt"] = SentAt?.UtcDateTime.ToString("O"),
        ["messageId"] = MessageId,
        ["subject"] = Subject,
        ["sender"] = Sender,
        ["recipients"] = Recipients,
        ["headers"] = Convert.ToBase64String(Headers),
        ["structure"] = Structure is null ? null : JsonNode.Parse(Structure),
        ["body"] = Body
    }.ToJsonString();

    /// <summary>Reads a seekable message from its start; the position afterwards is undefined.</summary>
    public static async Task<MailMetadata> ReadAsync(Stream message, CancellationToken ct)
    {
        var headers = await HeaderBlockAsync(message, ct);
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 20;
        message.Position = 0;
        if (MimeBounds.Fits(message))
        {
            message.Position = 0;
            try
            {
                using var parsed = await MimeMessage.LoadAsync(options, message, persistent: true, ct);
                var body = new StringBuilder();
                var names = new List<string>();
                var structure = parsed.Body is null ? null : Describe(parsed.Body, body, names)?.ToJsonString();
                return From(parsed.Headers, headers, structure, body.ToString(), names, opaque: false);
            }
            catch (FormatException) { }
        }
        HeaderList list;
        try { list = await HeaderList.LoadAsync(options, new MemoryStream(headers, writable: false), ct); }
        catch (FormatException) { list = []; }
        return From(list, headers, null, "", [], opaque: true);
    }

    private static MailMetadata From(HeaderList headers, byte[] block, string? structure, string body,
        IReadOnlyList<string> names, bool opaque)
    {
        using var message = new MimeMessage();
        message.Headers.Clear();
        foreach (var header in headers)
            if (header.Id is HeaderId.From or HeaderId.To or HeaderId.Cc or HeaderId.Subject or HeaderId.Date or HeaderId.MessageId &&
                header.RawValue.Length <= MaximumHeaderBytes)
                message.Headers.Add(header.Clone());
        var date = message.Headers.Contains(HeaderId.Date) && message.Date != DateTimeOffset.MinValue ? message.Date : (DateTimeOffset?)null;
        return new(date?.ToUniversalTime(),
            message.Headers.Contains(HeaderId.MessageId) ? Clean(message.MessageId, 998) : null,
            Clean(message.Subject, MaximumSubject),
            Clean(message.From.ToString(), MaximumAddresses),
            Clean(string.Join(", ", message.To.Concat(message.Cc).Select(x => x.ToString())), MaximumAddresses),
            block, structure, Truncate(Printable(body), MaximumBodyBytes), names, opaque);
    }

    private static JsonObject? Describe(MimeEntity entity, StringBuilder body, List<string> names)
    {
        var result = new JsonObject { ["type"] = Clean(entity.ContentType.MimeType.ToLowerInvariant(), 100) };
        if (entity.ContentDisposition?.Disposition is { } disposition) result["disposition"] = Clean(disposition.ToLowerInvariant(), 40);
        if (entity is Multipart multipart)
        {
            result["parts"] = new JsonArray(multipart.Select(x => (JsonNode?)Describe(x, body, names)).ToArray());
            return result;
        }
        if (entity is MessagePart attached)
        {
            if (attached.Message?.Body is { } inner) result["parts"] = new JsonArray(Describe(inner, body, names));
            return result;
        }
        if (entity is not MimePart part) return result;
        var name = Clean(part.FileName, 255);
        if (name is not null)
        {
            result["fileName"] = name;
            if (names.Count < MaximumFileNames) names.Add(name);
        }
        if (part.ContentType.Charset is { } charset) result["charset"] = Clean(charset, 40);
        result["encoding"] = part.ContentTransferEncoding.ToString().ToLowerInvariant();
        result["size"] = part.Content?.Stream?.Length ?? 0;
        if (part is TextPart text && !text.IsAttachment && body.Length < MaximumBodyBytes && part.Content is not null)
        {
            var value = Decode(text);
            body.Append(text.IsHtml ? HtmlToText(value) : value).Append('\n');
        }
        return result;
    }

    // Only the beginning of a part is decoded: search does not need more, and memory stays bounded.
    private static string Decode(TextPart part)
    {
        using var sink = new Bounded(MaximumPartBytes);
        part.Content!.DecodeTo(sink);
        var encoding = Encoding.UTF8;
        try { if (part.ContentType.CharsetEncoding is { } declared) encoding = declared; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
        return encoding.GetString(sink.Data.GetBuffer(), 0, (int)sink.Data.Length);
    }

    private static string HtmlToText(string html)
    {
        var tokenizer = new HtmlTokenizer(new StringReader(html));
        var text = new StringBuilder();
        var hidden = 0;
        while (tokenizer.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag)
            {
                if (tag.Id is HtmlTagId.Script or HtmlTagId.Style && !tag.IsEmptyElement) hidden += tag.IsEndTag ? -1 : 1;
                text.Append(' ');
            }
            else if (hidden <= 0 && token is HtmlDataToken data && token.Kind == HtmlTokenKind.Data) text.Append(data.Data);
        }
        return text.ToString();
    }

    private static async Task<byte[]> HeaderBlockAsync(Stream message, CancellationToken ct)
    {
        message.Position = 0;
        var buffer = new byte[MaximumHeaderBytes];
        var length = await message.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        var head = buffer.AsSpan(0, length);
        var end = head.IndexOf("\r\n\r\n"u8);
        if (end >= 0) return head[..(end + 4)].ToArray();
        var line = head.LastIndexOf("\r\n"u8);
        return line < 0 ? head.ToArray() : head[..(line + 2)].ToArray();
    }

    // PostgreSQL text holds neither NUL nor unpaired surrogates.
    private static string Printable(string value)
    {
        var result = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            if (rune.Value is '\t' or '\n' or '\r' || !Rune.IsControl(rune))
                result.Append(rune.ToString());
        return result.ToString();
    }

    private static string Truncate(string value, int bytes)
    {
        var used = 0;
        var length = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            used += rune.Utf8SequenceLength;
            if (used > bytes) return value[..length];
            length += rune.Utf16SequenceLength;
        }
        return value;
    }

    private static string? Clean(string? value, int maximum)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var clean = Printable(value).ReplaceLineEndings(" ").Trim();
        if (clean.Length == 0) return null;
        if (clean.Length <= maximum) return clean;
        return clean[..(char.IsHighSurrogate(clean[maximum - 1]) ? maximum - 1 : maximum)];
    }

    private sealed class Bounded(int maximum) : Stream
    {
        public MemoryStream Data { get; } = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Data.Length;
        public override long Position { get => Data.Length; set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) =>
            Data.Write(buffer[..(int)Math.Min(buffer.Length, maximum - Data.Length)]);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) Data.Dispose();
            base.Dispose(disposing);
        }
    }
}
