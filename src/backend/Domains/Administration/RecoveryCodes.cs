using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Administration;

/// <summary>Single-use codes for a lost authenticator. Only their digests are stored; with 80 random bits
/// each, a plain digest cannot be reversed.</summary>
public static class RecoveryCodes
{
    public const int Count = 10;

    public static IReadOnlyList<string> Generate() => Enumerable.Range(0, Count)
        .Select(_ => string.Join('-', Totp.Base32(RandomNumberGenerator.GetBytes(10)).Chunk(4).Select(group => new string(group))))
        .ToArray();

    /// <summary>The 16 characters of a typed code, or null when the text cannot be one.</summary>
    public static string? Normalize(string? typed)
    {
        if (typed is null || typed.Length > 40) return null;
        var value = typed.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        return value.Length == 16 && value.All(c => c is >= 'A' and <= 'Z' or >= '2' and <= '7') ? value : null;
    }

    public static byte[] Digest(string normalized) => SHA256.HashData(Encoding.ASCII.GetBytes(normalized));
}
