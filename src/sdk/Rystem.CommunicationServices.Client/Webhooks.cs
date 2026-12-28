using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rystem.CommunicationServices.Client;

/// <summary>Checks that a webhook request comes from the service and is recent, and reads its event. Thread safe.
/// <para>Give it the body exactly as it arrived, before anything parses it. A delivery can arrive more than once:
/// remember <see cref="EmailEvent.Id"/> and act on each one once.</para></summary>
public sealed class RystemWebhookVerifier
{
    private const string SecretPrefix = "whsec_";
    private const int SecretBytes = 32;
    // The service sends at most 8 KiB.
    private const int MaximumBodyBytes = 64 * 1024;
    private const int MaximumSignatureCharacters = 4096;
    private readonly byte[][] keys;
    private readonly long tolerance;
    private readonly TimeProvider time;

    /// <param name="secrets">The signing secrets of the endpoint, <c>whsec_…</c>: one, or two during a rotation.</param>
    /// <param name="tolerance">How far the timestamp of a request may be from this clock. Default: 300 seconds.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <exception cref="ArgumentException">A secret is not one of the service.</exception>
    public RystemWebhookVerifier(IEnumerable<string> secrets, TimeSpan? tolerance = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        keys = secrets.Select(Key).ToArray();
        if (keys.Length == 0) throw new ArgumentException("A verifier needs a secret.", nameof(secrets));
        var window = tolerance ?? TimeSpan.FromSeconds(300);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero, nameof(tolerance));
        this.tolerance = (long)window.TotalSeconds;
        time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The event of a genuine and recent request.</summary>
    /// <param name="header">The values of a request header by name, for example
    /// <c>name =&gt; request.Headers[name]</c>. Names are asked in lower case.</param>
    /// <param name="body">The body as it arrived.</param>
    /// <exception cref="RystemWebhookVerificationException">The request is to be refused.</exception>
    public EmailEvent Verify(Func<string, IEnumerable<string?>> header, ReadOnlyMemory<byte> body) =>
        TryVerify(header, body, out var verified) ? verified : throw new RystemWebhookVerificationException();

    /// <summary>As <see cref="Verify"/>, without an exception.</summary>
    public bool TryVerify(Func<string, IEnumerable<string?>> header, ReadOnlyMemory<byte> body,
        [NotNullWhen(true)] out EmailEvent? verified)
    {
        ArgumentNullException.ThrowIfNull(header);
        verified = null;
        if (body.Length > MaximumBodyBytes || Single(header, "webhook-id") is not { } id ||
            Single(header, "webhook-timestamp") is not { } timestamp ||
            Single(header, "webhook-signature") is not { Length: <= MaximumSignatureCharacters } signatures)
            return false;
        if (!id.All(c => c is > ' ' and < '\u007f') || timestamp.Length > 18 || !timestamp.All(char.IsAsciiDigit) ||
            Math.Abs(time.GetUtcNow().ToUnixTimeSeconds() - long.Parse(timestamp, CultureInfo.InvariantCulture)) > tolerance)
            return false;
        if (!Signed(Encoding.ASCII.GetBytes($"{id}.{timestamp}."), body.Span, signatures)) return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            var read = ResponseJson.Event(document.RootElement);
            if (read.SpecVersion != "1" || !string.Equals(read.Id, id, StringComparison.Ordinal)) return false;
            verified = read;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static byte[] Key(string? secret)
    {
        var bytes = new byte[SecretBytes + 3];
        return secret is not null && secret.StartsWith(SecretPrefix, StringComparison.Ordinal) &&
            Convert.TryFromBase64String(secret[SecretPrefix.Length..], bytes, out var written) && written == SecretBytes
            ? bytes[..SecretBytes]
            : throw new ArgumentException("A webhook secret is whsec_ followed by the base64 of 32 bytes.", "secrets");
    }

    private static string? Single(Func<string, IEnumerable<string?>> header, string name) =>
        header(name)?.Take(2).ToArray() is [{ Length: > 0 } value] ? value : null;

    // Every entry is compared with the signature of every secret, each in constant time.
    private bool Signed(byte[] prefix, ReadOnlySpan<byte> body, string signatures)
    {
        var entries = signatures.Split(' ').Where(x => x.StartsWith("v1,", StringComparison.Ordinal))
            .Select(x => Encoding.ASCII.GetBytes(x)).ToArray();
        var matched = false;
        foreach (var key in keys)
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hmac.AppendData(prefix);
            hmac.AppendData(body);
            var expected = Encoding.ASCII.GetBytes("v1," + Convert.ToBase64String(hmac.GetHashAndReset()));
            foreach (var entry in entries) matched |= CryptographicOperations.FixedTimeEquals(entry, expected);
        }
        return matched;
    }
}

/// <summary>A webhook request to refuse. It does not say why, so that a sender learns nothing from it.</summary>
public sealed class RystemWebhookVerificationException : Exception
{
    /// <summary>The only failure there is.</summary>
    public RystemWebhookVerificationException() : base("The webhook request is not authentic, recent or readable.") { }
}
