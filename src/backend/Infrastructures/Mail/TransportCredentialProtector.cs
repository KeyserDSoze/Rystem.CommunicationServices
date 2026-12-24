using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Versioned AES-256-GCM protection of relay passwords, with a key of its own.</summary>
public sealed class TransportCredentialProtector : ITransportCredentialProtector, IDisposable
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

    public TransportCredentialProtector(string keyId, byte[] key)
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

    public ProtectedCredential Protect(RelayCredentialContext context, string password)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(password);
        var plaintext = StrictUtf8.GetBytes(password);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var envelope = new byte[HeaderLength + plaintext.Length];
                if (envelope.Length > MaximumEnvelopeLength) throw new ArgumentException("Password is too long.", nameof(password));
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

    public string Unprotect(RelayCredentialContext context, ProtectedCredential credential)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(credential);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var envelope = credential.Envelope;
            if (credential.KeyId != keyId || envelope.Length <= HeaderLength || envelope.Length > MaximumEnvelopeLength ||
                envelope[0] != FormatVersion)
                throw new CryptographicException("Relay credential could not be authenticated.");
            var plaintext = new byte[envelope.Length - HeaderLength];
            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(envelope.AsSpan(1, NonceLength), envelope.AsSpan(HeaderLength),
                    envelope.AsSpan(1 + NonceLength, TagLength), plaintext, AssociatedData(context, keyId));
                return StrictUtf8.GetString(plaintext);
            }
            catch (CryptographicException)
            {
                throw new CryptographicException("Relay credential could not be authenticated.");
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }

    // Length-prefixed fields, so no value can be moved into its neighbour.
    private static byte[] AssociatedData(RelayCredentialContext context, string keyId)
    {
        using var data = new MemoryStream();
        foreach (var value in new[] { "rystem-relay-credential-v1", keyId, context.Owner.ToString("N"),
            context.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), context.Host,
            context.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ((int)context.Tls).ToString(System.Globalization.CultureInfo.InvariantCulture), context.Username })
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
