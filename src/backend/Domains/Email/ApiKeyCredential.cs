using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>One-time credential material. Never persist or log this object or the revealed token.</summary>
public sealed class NewApiKey
{
    private string? token;
    private readonly byte[] digest;
    internal NewApiKey(Guid id, string token, byte[] digest)
    {
        Id = id;
        this.token = token;
        this.digest = digest;
    }

    public Guid Id { get; }
    public string? RevealOnce() => Interlocked.Exchange(ref token, null);
    public byte[] CopyDigest() => (byte[])digest.Clone();
    public override string ToString() => "NewApiKey [redacted]";
}

/// <summary>Versioned, canonical bearer credential. This is not a storage or authorization boundary.</summary>
public static class ApiKeyCredential
{
    private const string Prefix = "rystem_v1_";
    private const int PublicIdLength = 32;
    private const int SecretLength = 64;
    public const int DigestLength = 32;
    public const int TokenLength = 107;

    public static NewApiKey Generate()
    {
        var id = Guid.NewGuid();
        var random = RandomNumberGenerator.GetBytes(32);
        try
        {
            var token = Prefix + id.ToString("N") + "." + Convert.ToHexStringLower(random);
            return new(id, token, Hash(token));
        }
        finally { CryptographicOperations.ZeroMemory(random); }
    }

    // Public ID is an untrusted lookup selector until verification succeeds.
    public static bool TryDigest(string? token, out Guid id, out byte[] digest)
    {
        id = Guid.Empty;
        digest = [];
        if (token is not { Length: TokenLength } || !token.StartsWith(Prefix, StringComparison.Ordinal) ||
            token[Prefix.Length + PublicIdLength] != '.') return false;

        var publicPart = token.AsSpan(Prefix.Length, PublicIdLength);
        var secret = token.AsSpan(Prefix.Length + PublicIdLength + 1, SecretLength);
        if (!IsLowerHex(publicPart) || !IsLowerHex(secret) ||
            !Guid.TryParseExact(publicPart, "N", out var parsed) || parsed == Guid.Empty) return false;

        digest = Hash(token);
        id = parsed;
        return true;
    }

    public static bool Verify(string? token, Guid expectedId, ReadOnlySpan<byte> expectedDigest)
    {
        if (expectedId == Guid.Empty || expectedDigest.Length != DigestLength ||
            !TryDigest(token, out var actualId, out var actualDigest)) return false;
        try
        {
            var matches = CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest);
            return actualId == expectedId && matches;
        }
        finally { CryptographicOperations.ZeroMemory(actualDigest); }
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }

    private static byte[] Hash(string token)
    {
        var bytes = Encoding.ASCII.GetBytes(token);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
