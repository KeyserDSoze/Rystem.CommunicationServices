using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Authentication;

/// <summary>What an app password may be used for (009-FR-002).</summary>
[Flags]
public enum MailScopes { None = 0, Imap = 1, Smtp = 2, Rest = 4 }

public static class MailScopeNames
{
    private static readonly (string Name, MailScopes Scope)[] All =
        [("imap", MailScopes.Imap), ("smtp", MailScopes.Smtp), ("rest", MailScopes.Rest)];

    /// <summary>Null when nothing or something unknown was named.</summary>
    public static MailScopes? Parse(IReadOnlyList<string>? names)
    {
        var result = MailScopes.None;
        foreach (var name in names ?? [])
        {
            var found = All.FirstOrDefault(x => x.Name == name).Scope;
            if (found == MailScopes.None) return null;
            result |= found;
        }
        return result == MailScopes.None ? null : result;
    }

    public static string[] Names(MailScopes scopes) => All.Where(x => scopes.HasFlag(x.Scope)).Select(x => x.Name).ToArray();
}

/// <summary>Shown once; only the selector, salt and digest are kept.</summary>
public sealed record NewAppPassword(string Text, string Selector, byte[] Salt, int Iterations, byte[] Digest)
{
    public override string ToString() => "NewAppPassword [redacted]";
}

/// <summary>A server-generated mail password: "rym_", a public selector that finds its row, and a 130-bit secret
/// (009-FR-002).</summary>
public sealed class AppPassword
{
    public const int Iterations = 100_000;
    private const string Prefix = "rym_", Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private const int SelectorLength = 8, SecretLength = 26, SaltBytes = 16, DigestBytes = 32;
    private readonly string secret;

    private AppPassword(string selector, string secret) => (Selector, this.secret) = (selector, secret);

    public string Selector { get; }

    public static NewAppPassword Create()
    {
        var selector = RandomNumberGenerator.GetString(Alphabet, SelectorLength);
        var secret = RandomNumberGenerator.GetString(Alphabet, SecretLength);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return new(Prefix + selector + secret, selector, salt, Iterations, Digest(secret, salt, Iterations));
    }

    /// <summary>Accepts any case: some clients capitalise what is typed.</summary>
    public static AppPassword? TryParse(string? value)
    {
        if (value is null || value.Length != Prefix.Length + SelectorLength + SecretLength) return null;
        var text = value.ToLowerInvariant();
        if (!text.StartsWith(Prefix, StringComparison.Ordinal) || text.AsSpan(Prefix.Length).ContainsAnyExcept(Alphabet)) return null;
        return new(text.Substring(Prefix.Length, SelectorLength), text[(Prefix.Length + SelectorLength)..]);
    }

    public bool Matches(byte[] salt, int iterations, byte[] digest) =>
        CryptographicOperations.FixedTimeEquals(Digest(secret, salt, iterations), digest);

    public override string ToString() => "AppPassword [redacted]";

    private static byte[] Digest(string secret, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(secret), salt, iterations, HashAlgorithmName.SHA256, DigestBytes);
}
