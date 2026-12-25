using System.Buffers;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Authentication;

public sealed record SaslCredentials(string User, string Secret)
{
    public override string ToString() => "SaslCredentials [redacted]";
}

/// <summary>SASL PLAIN (RFC 4616). Nobody may act for another user.</summary>
public static class SaslPlain
{
    private const int MaximumPart = 255;
    private static readonly UTF8Encoding Strict = new(false, true);

    public static SaslCredentials? Parse(ReadOnlySpan<byte> message)
    {
        var first = message.IndexOf((byte)0);
        if (first < 0 || first > MaximumPart) return null;
        var rest = message[(first + 1)..];
        var second = rest.IndexOf((byte)0);
        if (second is < 1 or > MaximumPart) return null;
        var secret = rest[(second + 1)..];
        if (secret.Length is < 1 or > MaximumPart || secret.Contains((byte)0)) return null;
        try
        {
            var user = Strict.GetString(rest[..second]);
            if (user.Any(char.IsControl) || first > 0 && Strict.GetString(message[..first]) != user) return null;
            return new(user, Strict.GetString(secret));
        }
        catch (DecoderFallbackException) { return null; }
    }
}

/// <summary>The base64 lines of a SASL exchange (RFC 4422): strict, bounded, "=" for an empty response.</summary>
public static class SaslText
{
    private static readonly SearchValues<char> Alphabet =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=");

    public static byte[]? Decode(string text, int maximum)
    {
        if (text == "=") return [];
        if (text.Length is 0 || text.Length % 4 != 0 || text.Length / 4 * 3 > maximum + 3 || text.AsSpan().ContainsAnyExcept(Alphabet))
            return null;
        var buffer = new byte[text.Length / 4 * 3];
        return Convert.TryFromBase64String(text, buffer, out var written) && written <= maximum ? buffer[..written] : null;
    }
}
