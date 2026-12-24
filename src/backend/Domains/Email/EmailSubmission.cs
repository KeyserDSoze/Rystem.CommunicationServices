using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Validated immutable email content; not a transport permit or persistent idempotency record.</summary>
public sealed class EmailSubmission
{
    public const int MaximumRecipients = 20;
    public const int MaximumSubjectBytes = 200;
    public const int MaximumBodyBytes = 32 * 1024;
    public const int MaximumIdempotencyKeyLength = 128;
    public const string FingerprintVersion = "rystem.email.submission.v1";
    public const string HtmlFingerprintVersion = "rystem.email.submission.v2";
    private static readonly UTF8Encoding StrictUtf8 = new(false,true);
    private readonly byte[] fingerprint;

    private EmailSubmission(Guid senderId,string from,string[] recipients,string subject,string? textBody,string? htmlBody,
        string idempotencyKey)
    {
        SenderId=senderId;
        From=from;
        Recipients=Array.AsReadOnly(recipients);
        Subject=subject;
        TextBody=textBody;
        HtmlBody=htmlBody;
        IdempotencyKey=idempotencyKey;
        fingerprint=ComputeFingerprint();
    }

    public Guid SenderId { get; }
    [JsonIgnore] public string From { get; }
    [JsonIgnore] public IReadOnlyList<string> Recipients { get; }
    [JsonIgnore] public string Subject { get; }
    [JsonIgnore] public string? TextBody { get; }
    [JsonIgnore] public string? HtmlBody { get; }
    [JsonIgnore] public int FingerprintVersionNumber => HtmlBody is null?1:2;
    [JsonIgnore] public string IdempotencyKey { get; }
    public byte[] CopyFingerprint() => (byte[])fingerprint.Clone();
    public override string ToString() => "EmailSubmission [redacted]";

    public static EmailSubmission? TryCreate(Guid senderId,string? from,IReadOnlyCollection<string?>? recipients,
        string? subject,string? textBody,string? idempotencyKey)
        => TryCreate(senderId,from,recipients,subject,textBody,null,idempotencyKey);

    public static EmailSubmission? TryCreate(Guid senderId,string? from,IReadOnlyCollection<string?>? recipients,
        string? subject,string? textBody,string? htmlBody,string? idempotencyKey)
    {
        if (senderId==Guid.Empty || SenderAddress.Normalize(from) is not { } normalizedFrom ||
            recipients is null || recipients.Count is < 1 or > MaximumRecipients ||
            !IsValidIdempotencyKey(idempotencyKey) ||
            string.IsNullOrWhiteSpace(subject) || subject.Length>MaximumSubjectBytes ||
            subject.Any(c=>char.IsControl(c) || c is '\u2028' or '\u2029') ||
            !TryNormalizeBody(textBody,out var normalizedText) ||
            !TryNormalizeBody(htmlBody,out var normalizedHtml) ||
            normalizedText is null && normalizedHtml is null) return null;
        try { if (StrictUtf8.GetByteCount(subject)>MaximumSubjectBytes) return null; }
        catch (EncoderFallbackException) { return null; }

        var seen=new HashSet<string>(StringComparer.Ordinal);
        var normalizedRecipients=new List<string>(recipients.Count);
        foreach (var recipient in recipients)
        {
            var normalized=SenderAddress.Normalize(recipient);
            if (normalized is null || !seen.Add(normalized) || seen.Count>MaximumRecipients) return null;
            normalizedRecipients.Add(normalized);
        }
        if (normalizedRecipients.Count!=recipients.Count || normalizedRecipients.Count==0) return null;
        return new(senderId,normalizedFrom,normalizedRecipients.ToArray(),subject,normalizedText,normalizedHtml,idempotencyKey!);
    }

    public static bool IsValidIdempotencyKey(string? value) =>
        value is { Length: >=1 and <=MaximumIdempotencyKeyLength } &&
        value.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Version + length-prefixed UTF-8 fields, and recipient count as unsigned big-endian uint32.
    // Idempotency key and authenticated tenant/key scope belong to the persistent uniqueness constraint.
    private byte[] ComputeFingerprint()
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(hash,HtmlBody is null?FingerprintVersion:HtmlFingerprintVersion);
        AppendString(hash,SenderId.ToString("N"));
        AppendString(hash,From);
        AppendLength(hash,Recipients.Count);
        foreach (var recipient in Recipients) AppendString(hash,recipient);
        AppendString(hash,Subject);
        if (HtmlBody is null)
            AppendString(hash,TextBody!);
        else
        {
            AppendString(hash,TextBody ?? string.Empty);
            AppendString(hash,HtmlBody);
        }
        return hash.GetHashAndReset();
    }

    private static bool TryNormalizeBody(string? body,out string? normalized)
    {
        normalized=null;
        if (string.IsNullOrEmpty(body)) return true;
        if (body.Length>MaximumBodyBytes*2) return false;
        var value=body.Replace("\r\n","\n",StringComparison.Ordinal);
        if (value.Length>MaximumBodyBytes || value.Any(c=>char.IsControl(c) && c is not ('\n' or '\t')))
            return false;
        try
        {
            if (StrictUtf8.GetByteCount(value)>MaximumBodyBytes) return false;
        }
        catch (EncoderFallbackException) { return false; }
        normalized=value;
        return true;
    }

    private static void AppendString(IncrementalHash hash,string value)
    {
        var bytes=StrictUtf8.GetBytes(value);
        try
        {
            AppendLength(hash,bytes.Length);
            hash.AppendData(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void AppendLength(IncrementalHash hash,int length)
    {
        Span<byte> size=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(size,(uint)length);
        hash.AppendData(size);
    }
}
