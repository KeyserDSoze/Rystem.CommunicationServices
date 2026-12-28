using System.Security.Cryptography;

namespace Rystem.CommunicationServices.Client;

/// <summary>Idempotency keys of the send and upload routes.</summary>
public static class IdempotencyKey
{
    /// <summary>A new random key of 32 hexadecimal characters.</summary>
    public static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    internal static string Require(string value) =>
        value is { Length: >= 1 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? value
            : throw new ArgumentException("An idempotency key is 1 to 128 ASCII letters, digits, '.', '_' or '-'.");
}
