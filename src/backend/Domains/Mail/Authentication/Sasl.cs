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

/// <summary>The two bearer token mechanisms of mail programs: OAUTHBEARER (RFC 7628) and XOAUTH2.</summary>
public static class SaslBearer
{
    public const int MaximumToken = 8192;
    /// <summary>The error challenge of RFC 7628 for a token that is refused: {"status":"invalid_token"}.</summary>
    public const string InvalidToken = "eyJzdGF0dXMiOiJpbnZhbGlkX3Rva2VuIn0=";
    private const int MaximumUser = 320, MaximumPairs = 8;
    private const char Separator = '\u0001';
    private static readonly UTF8Encoding Strict = new(false, true);
    // b64token of RFC 6750.
    private static readonly SearchValues<char> Token =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~+/=");

    /// <summary>The user must be named: it selects the organization.</summary>
    public static SaslCredentials? ParseOAuthBearer(ReadOnlySpan<byte> message)
    {
        if (Text(message) is not { } text) return null;
        var end = text.IndexOf(Separator);
        if (end < 0) return null;
        var header = text[..end].Split(',');
        // No channel binding, one authorization identity and the closing comma.
        if (header is not [("n" or "y"), var identity, ""] || !identity.StartsWith("a=", StringComparison.Ordinal)) return null;
        var user = Unescape(identity[2..]);
        return user is null ? null : Credentials(user, text[(end + 1)..], userKey: false);
    }

    public static SaslCredentials? ParseXOAuth2(ReadOnlySpan<byte> message) =>
        Text(message) is { } text ? Credentials(null, text, userKey: true) : null;

    private static string? Text(ReadOnlySpan<byte> message)
    {
        if (message.Length > MaximumToken + 2048 || message.IndexOf((byte)0) >= 0) return null;
        try { return Strict.GetString(message); }
        catch (DecoderFallbackException) { return null; }
    }

    // key=value pairs, each ended by the separator, and one more separator at the end.
    private static SaslCredentials? Credentials(string? user, string pairs, bool userKey)
    {
        if (!pairs.EndsWith("\u0001\u0001", StringComparison.Ordinal)) return null;
        var parts = pairs[..^2].Split(Separator);
        if (parts.Length > MaximumPairs) return null;
        string? token = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || !seen.Add(part[..equals])) return null;
            var (key, value) = (part[..equals], part[(equals + 1)..]);
            if (key == "auth")
            {
                if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
                token = value[7..];
            }
            else if (key == "user" && userKey) user = value;
        }
        if (token is not { Length: > 0 and <= MaximumToken } || token.AsSpan().ContainsAnyExcept(Token)) return null;
        return user is { Length: > 0 and <= MaximumUser } && !user.Any(char.IsControl) ? new(user, token) : null;
    }

    private static string? Unescape(string value)
    {
        if (!value.Contains('=')) return value;
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '=') text.Append(value[i]);
            else if (i + 2 < value.Length && value.AsSpan(i, 3) is "=2C") { text.Append(','); i += 2; }
            else if (i + 2 < value.Length && value.AsSpan(i, 3) is "=3D") { text.Append('='); i += 2; }
            else return null;
        }
        return text.ToString();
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
