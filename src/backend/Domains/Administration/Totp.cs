using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Administration;

/// <summary>RFC 6238 time-based codes with the parameters every authenticator app accepts:
/// SHA-1, six digits, thirty seconds and one step of clock drift.</summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int Digits = 6, PeriodSeconds = 30, Drift = 1;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static long Step(DateTimeOffset time) => time.ToUnixTimeSeconds() / PeriodSeconds;

    public static string Code(ReadOnlySpan<byte> secret, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> mac = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, mac);
        var value = BinaryPrimitives.ReadInt32BigEndian(mac[(mac[^1] & 15)..]) & int.MaxValue;
        var modulus = 1;
        for (var i = 0; i < digits; i++) modulus *= 10;
        return (value % modulus).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>The time step the code belongs to, or null. A step that was already accepted, and any step
    /// before it, is refused, so a code works once.</summary>
    public static long? Match(ReadOnlySpan<byte> secret, string? code, DateTimeOffset now, long lastAcceptedStep)
    {
        if (code is null || code.Length > 16) return null;
        var typed = code.Replace(" ", "", StringComparison.Ordinal);
        if (typed.Length != Digits || !typed.All(char.IsAsciiDigit)) return null;
        var bytes = Encoding.ASCII.GetBytes(typed);
        var current = Step(now);
        long? matched = null;
        // Every step of the window is computed, whether or not an earlier one matched.
        for (var step = current - Drift; step <= current + Drift; step++)
            if (CryptographicOperations.FixedTimeEquals(bytes, Encoding.ASCII.GetBytes(Code(secret, step))) &&
                step > lastAcceptedStep && matched is null)
                matched = step;
        return matched;
    }

    /// <summary>RFC 4648 base32 without padding, the form authenticator apps accept.</summary>
    public static string Base32(ReadOnlySpan<byte> value)
    {
        var text = new StringBuilder((value.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var item in value)
        {
            buffer = (buffer << 8 | item) & 0xFFFF;
            for (bits += 8; bits >= 5; bits -= 5) text.Append(Alphabet[buffer >> (bits - 5) & 31]);
        }
        if (bits > 0) text.Append(Alphabet[buffer << (5 - bits) & 31]);
        return text.ToString();
    }

    public static string ProvisioningUri(string account, ReadOnlySpan<byte> secret) =>
        $"otpauth://totp/Rystem:{Uri.EscapeDataString(account)}?secret={Base32(secret)}&issuer=Rystem&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";
}
