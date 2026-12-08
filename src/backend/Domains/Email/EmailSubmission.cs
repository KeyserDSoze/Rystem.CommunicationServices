using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Validated immutable plain-text submission; not a transport permit or persistent idempotency record.</summary>
public sealed class EmailSubmission
{
    public const int MaximumRecipients = 20;
    public const int MaximumSubjectBytes = 200;
    public const int MaximumBodyBytes = 32 * 1024;
    public const int MaximumIdempotencyKeyLength = 128;
    public const string FingerprintVersion = "rystem.email.submission.v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false,true);
    private readonly byte[] fingerprint;

    private EmailSubmission(Guid senderId,string from,string[] recipients,string subject,string textBody,string idempotencyKey)
    {
        SenderId=senderId;
        From=from;
        Recipients=Array.AsReadOnly(recipients);
        Subject=subject;
        TextBody=textBody;
        IdempotencyKey=idempotencyKey;
        fingerprint=ComputeFingerprint();
    }

    public Guid SenderId { get; }
    [JsonIgnore] public string From { get; }
    [JsonIgnore] public IReadOnlyList<string> Recipients { get; }
    [JsonIgnore] public string Subject { get; }
    [JsonIgnore] public string TextBody { get; }
    [JsonIgnore] public string IdempotencyKey { get; }
    public byte[] CopyFingerprint() => (byte[])fingerprint.Clone();
    public override string ToString() => "EmailSubmission [redacted]";

    public static EmailSubmission? TryCreate(Guid senderId,string? from,IReadOnlyCollection<string?>? recipients,
        string? subject,string? textBody,string? idempotencyKey)
    {
        if (senderId==Guid.Empty || SenderAddress.Normalize(from) is not { } normalizedFrom ||
            recipients is null || recipients.Count is < 1 or > MaximumRecipients ||
            !IsValidIdempotencyKey(idempotencyKey) ||
            string.IsNullOrWhiteSpace(subject) || subject.Length>MaximumSubjectBytes ||
            subject.Any(c=>char.IsControl(c) || c is '\u2028' or '\u2029') ||
            string.IsNullOrEmpty(textBody) || textBody.Length>MaximumBodyBytes*2) return null;
        var normalizedBody=textBody.Replace("\r\n","\n",StringComparison.Ordinal);
        if (normalizedBody.Length>MaximumBodyBytes ||
            normalizedBody.Any(c=>char.IsControl(c) && c is not ('\n' or '\t'))) return null;
        try
        {
            if (StrictUtf8.GetByteCount(subject)>MaximumSubjectBytes ||
                StrictUtf8.GetByteCount(normalizedBody)>MaximumBodyBytes) return null;
        }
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
        return new(senderId,normalizedFrom,normalizedRecipients.ToArray(),subject,normalizedBody,idempotencyKey!);
    }

    public static bool IsValidIdempotencyKey(string? value) =>
        value is { Length: >=1 and <=MaximumIdempotencyKeyLength } &&
        value.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Version + length-prefixed UTF-8 fields, and recipient count as unsigned big-endian uint32.
    // Idempotency key and authenticated tenant/key scope belong to the persistent uniqueness constraint.
    private byte[] ComputeFingerprint()
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(hash,FingerprintVersion);
        AppendString(hash,SenderId.ToString("N"));
        AppendString(hash,From);
        AppendLength(hash,Recipients.Count);
        foreach (var recipient in Recipients) AppendString(hash,recipient);
        AppendString(hash,Subject);
        AppendString(hash,TextBody);
        return hash.GetHashAndReset();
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
