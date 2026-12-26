using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Marketplace;

/// <summary>The hub's webhook signature: "t={unix seconds},v1={hex HMAC-SHA256}" over
/// "{t}.{event ID}.{event type}.{raw body}" with the signing secret.</summary>
public static class WebhookSignature
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    public static bool Verify(string secret, string? header, string? eventId, string? eventType, ReadOnlySpan<byte> body,
        DateTimeOffset now)
    {
        if (header is not { Length: <= 100 } || string.IsNullOrEmpty(eventId) || string.IsNullOrEmpty(eventType)) return false;
        var parts = header.Split(',');
        if (parts.Length != 2 || !parts[0].StartsWith("t=", StringComparison.Ordinal) ||
            !parts[1].StartsWith("v1=", StringComparison.Ordinal) || parts[1].Length != 3 + 2 * HMACSHA256.HashSizeInBytes ||
            !long.TryParse(parts[0].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - seconds) > (long)Window.TotalSeconds) return false;
        byte[] sent;
        try { sent = Convert.FromHexString(parts[1].AsSpan(3)); }
        catch (FormatException) { return false; }
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.UTF8.GetBytes($"{parts[0][2..]}.{eventId}.{eventType}."));
        hmac.AppendData(body);
        return CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), sent);
    }

    /// <summary>Compares the static key in a time that does not depend on either value.</summary>
    public static bool SameKey(string expected, string? actual) => CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(actual ?? "")))
        && !string.IsNullOrEmpty(actual);
}
