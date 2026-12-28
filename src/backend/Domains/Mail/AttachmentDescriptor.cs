using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>One attachment as it is sent and fingerprinted (001). A name is normalized to NFC and otherwise never
/// rewritten; what breaks a rule is refused.</summary>
public sealed record AttachmentDescriptor
{
    public const long MaximumLength = AttachmentPolicy.CeilingBytes;
    public const int MaximumFileNameBytes = 255;
    public const int MaximumTokenLength = 127;
    private const string Tag = "rystem.email.attachment.v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private AttachmentDescriptor(string fileName, string mediaType, long length, string sha256) =>
        (FileName, MediaType, Length, Sha256) = (fileName, mediaType, length, sha256);

    public string FileName { get; }
    /// <summary>Lower case, type/subtype without parameters. It is what the caller declared, not what the bytes are.</summary>
    public string MediaType { get; }
    public long Length { get; }
    /// <summary>Lower-case hex of the content.</summary>
    public string Sha256 { get; }
    public override string ToString() => "AttachmentDescriptor [redacted]";

    public static AttachmentDescriptor? TryCreate(string? fileName, string? mediaType, long length, string? sha256) =>
        NormalizeFileName(fileName) is { } name && NormalizeMediaType(mediaType) is { } type &&
        length is >= 1 and <= MaximumLength && sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit)
            ? new(name, type, length, sha256.ToLowerInvariant()) : null;

    public byte[] Digest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        foreach (var value in new[] { Tag, FileName, MediaType })
        {
            var bytes = StrictUtf8.GetBytes(value);
            BinaryPrimitives.WriteUInt32BigEndian(number, (uint)bytes.Length);
            hash.AppendData(number[..4]);
            hash.AppendData(bytes);
        }
        BinaryPrimitives.WriteUInt64BigEndian(number, (ulong)Length);
        hash.AppendData(number);
        hash.AppendData(Convert.FromHexString(Sha256));
        return hash.GetHashAndReset();
    }

    public static string? NormalizeFileName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1024 || value.Any(Forbidden)) return null;
        try
        {
            var name = value.Normalize(NormalizationForm.FormC);
            return name is "." or ".." || name[0] == ' ' || name[^1] == ' ' ||
                StrictUtf8.GetByteCount(name) > MaximumFileNameBytes ? null : name;
        }
        catch (ArgumentException) { return null; } // unpaired surrogates
    }

    public static string? NormalizeMediaType(string? value)
    {
        var parts = value?.Split('/');
        if (parts is not { Length: 2 } || !parts.All(x => x.Length is >= 1 and <= MaximumTokenLength && x.All(Token)))
            return null;
        var type = value!.ToLowerInvariant();
        // Composite types would nest a message or a structure nobody here checks.
        return type.StartsWith("multipart/", StringComparison.Ordinal) || type.StartsWith("message/", StringComparison.Ordinal)
            ? null : type;
    }

    // RFC 2045 token: visible ASCII without the specials.
    private static bool Token(char c) => c is > ' ' and < '\u007f' && !"()<>@,;:\\\"/[]?=".Contains(c);

    private static bool Forbidden(char c) => char.IsControl(c) || c is '/' or '\\' or '\u2028' or '\u2029' or
        // Bidirectional controls: they make a name read as another one.
        '\u061c' or '\u200e' or '\u200f' or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069');
}
