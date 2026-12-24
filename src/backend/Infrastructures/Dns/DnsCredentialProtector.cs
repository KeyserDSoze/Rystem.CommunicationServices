using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>Versioned AES-256-GCM protection of provider secrets, with a key of its own.</summary>
public sealed class DnsCredentialProtector : IDnsCredentialProtector, IDisposable
{
    private const byte FormatVersion = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderLength = 1 + NonceLength + TagLength;
    private const int MaximumEnvelopeLength = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object gate = new();
    private readonly string keyId;
    private readonly byte[] key;
    private bool disposed;

    public DnsCredentialProtector(string keyId, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32 || key.All(value => value == 0))
            throw new ArgumentException("A nonzero 256-bit credential key is required.", nameof(key));
        if (string.IsNullOrEmpty(keyId) || keyId.Length > 64 ||
            keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Invalid credential key identifier.", nameof(keyId));
        this.keyId = keyId;
        this.key = key.ToArray();
    }

    public ProtectedCredential Protect(DnsCredentialContext context, string secret)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var plaintext = StrictUtf8.GetBytes(secret);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (plaintext.Length > MaximumEnvelopeLength - HeaderLength)
                    throw new ArgumentException("The secret is too long.", nameof(secret));
                var envelope = new byte[HeaderLength + plaintext.Length];
                envelope[0] = FormatVersion;
                RandomNumberGenerator.Fill(envelope.AsSpan(1, NonceLength));
                using var aes = new AesGcm(key, TagLength);
                aes.Encrypt(envelope.AsSpan(1, NonceLength), plaintext, envelope.AsSpan(HeaderLength),
                    envelope.AsSpan(1 + NonceLength, TagLength), AssociatedData(context, keyId));
                return new(keyId, envelope);
            }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public string Unprotect(DnsCredentialContext context, ProtectedCredential credential)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(credential);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var envelope = credential.Envelope;
            if (credential.KeyId != keyId || envelope.Length <= HeaderLength || envelope.Length > MaximumEnvelopeLength ||
                envelope[0] != FormatVersion)
                throw Refused();
            var plaintext = new byte[envelope.Length - HeaderLength];
            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(envelope.AsSpan(1, NonceLength), envelope.AsSpan(HeaderLength),
                    envelope.AsSpan(1 + NonceLength, TagLength), plaintext, AssociatedData(context, keyId));
                return StrictUtf8.GetString(plaintext);
            }
            catch (CryptographicException) { throw Refused(); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }

    private static CryptographicException Refused() => new("The DNS provider credential could not be authenticated.");

    // Length-prefixed fields, so no value can be moved into its neighbour.
    private static byte[] AssociatedData(DnsCredentialContext context, string keyId)
    {
        using var data = new MemoryStream();
        foreach (var value in new[] { "rystem-dns-credential-v1", keyId, context.TenantId.ToString("N"),
            context.ConnectionId.ToString("N"), ((int)context.Provider).ToString(System.Globalization.CultureInfo.InvariantCulture),
            context.ZoneResource, context.DirectoryId.ToString("N"), context.ApplicationId.ToString("N") })
        {
            var bytes = StrictUtf8.GetBytes(value);
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            data.Write(length);
            data.Write(bytes);
        }
        return data.ToArray();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            CryptographicOperations.ZeroMemory(key);
            disposed = true;
        }
    }
}
