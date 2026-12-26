using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Authentication;

/// <summary>Shown once to the administrator; only the digest is kept.</summary>
public sealed record NewInvitation(string Code, byte[] Digest)
{
    public override string ToString() => "NewInvitation [redacted]";
}

/// <summary>A one-time code an administrator hands to a mail user to open the mail settings page, for organizations
/// whose users have no identity provider: "rymi_" and a 160-bit secret.</summary>
public static class UserInvitation
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(72);
    private const string Prefix = "rymi_", Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private const int SecretLength = 32;

    public static NewInvitation Create()
    {
        var code = Prefix + RandomNumberGenerator.GetString(Alphabet, SecretLength);
        return new(code, Digest(code)!);
    }

    /// <summary>A fast digest suits a high-entropy secret, as for API keys.</summary>
    public static byte[]? Digest(string? code)
    {
        if (code is null || code.Length > 100) return null;
        var text = code.Trim().ToLowerInvariant();
        if (text.Length != Prefix.Length + SecretLength || !text.StartsWith(Prefix, StringComparison.Ordinal) ||
            text.AsSpan(Prefix.Length).ContainsAnyExcept(Alphabet)) return null;
        return SHA256.HashData(Encoding.ASCII.GetBytes(text));
    }
}
