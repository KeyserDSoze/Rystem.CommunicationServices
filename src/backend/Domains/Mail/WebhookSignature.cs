using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>The signature of a webhook request (specification 003, compatible with the symmetric v1 scheme of
/// Standard Webhooks): HMAC-SHA256 of "id.timestamp.body" with the 32 bytes of the secret.</summary>
public static class WebhookSignature
{
    public const int SecretBytes = 32, MaximumSecrets = 2;
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(300);
    private const string SecretPrefix = "whsec_";

    public static string SecretText(ReadOnlySpan<byte> key) => key.Length == SecretBytes
        ? SecretPrefix + Convert.ToBase64String(key) : throw new ArgumentException("A secret has 32 bytes.", nameof(key));

    public static byte[]? ParseSecret(string? text)
    {
        if (text is null || !text.StartsWith(SecretPrefix, StringComparison.Ordinal)) return null;
        var bytes = new byte[SecretBytes + 3];
        return Convert.TryFromBase64String(text[SecretPrefix.Length..], bytes, out var written) && written == SecretBytes
            ? bytes[..written] : null;
    }

    public static string Sign(ReadOnlySpan<byte> key, string id, long timestamp, ReadOnlySpan<byte> body) =>
        Signature(key, id, timestamp.ToString(CultureInfo.InvariantCulture), body);

    /// <summary>One signature for each valid secret, newest first.</summary>
    public static string Header(IReadOnlyList<byte[]> newestFirst, string id, long timestamp, ReadOnlySpan<byte> body)
    {
        if (newestFirst.Count is < 1 or > MaximumSecrets) throw new ArgumentException("One or two secrets sign.", nameof(newestFirst));
        var signatures = new string[newestFirst.Count];
        for (var index = 0; index < signatures.Length; index++) signatures[index] = Sign(newestFirst[index], id, timestamp, body);
        return string.Join(' ', signatures);
    }

    /// <summary>What a receiver does with one secret: the clock within five minutes and any v1 entry matching.
    /// The receiver also deduplicates by ID and compares it with the one in the body.</summary>
    public static bool Verify(ReadOnlySpan<byte> key, string? id, string? timestamp, string? signatures,
        ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(signatures) || timestamp is not { Length: > 0 and <= 18 } ||
            !timestamp.All(char.IsAsciiDigit)) return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - long.Parse(timestamp, CultureInfo.InvariantCulture)) > Tolerance.TotalSeconds)
            return false;
        var expected = Encoding.ASCII.GetBytes(Signature(key, id, timestamp, body));
        var matched = false;
        foreach (var entry in signatures.Split(' '))
            matched |= CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(entry), expected);
        return matched;
    }

    private static string Signature(ReadOnlySpan<byte> key, string id, string timestamp, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(Encoding.ASCII.GetBytes(id + "." + timestamp + "."));
        hmac.AppendData(body);
        return "v1," + Convert.ToBase64String(hmac.GetHashAndReset());
    }
}
