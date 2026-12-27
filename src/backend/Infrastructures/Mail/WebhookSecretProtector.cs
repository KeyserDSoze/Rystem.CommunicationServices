using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Versioned AES-256-GCM protection of webhook signing secrets, with a key of its own: the API encrypts
/// and the dispatcher decrypts.</summary>
public sealed class WebhookSecretProtector : IWebhookSecretProtector, IDisposable
{
    private const byte FormatVersion = 1;
    private const int NonceLength = 12, TagLength = 16, HeaderLength = 1 + NonceLength + TagLength;
    private readonly object gate = new();
    private readonly string keyId;
    private readonly byte[] key;
    private bool disposed;

    public WebhookSecretProtector(string keyId, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32 || key.All(value => value == 0))
            throw new ArgumentException("A nonzero 256-bit secret key is required.", nameof(key));
        if (string.IsNullOrEmpty(keyId) || keyId.Length > 64 ||
            keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Invalid secret key identifier.", nameof(keyId));
        this.keyId = keyId;
        this.key = key.ToArray();
    }

    public ProtectedWebhookSecret Protect(WebhookSecretContext context, ReadOnlySpan<byte> secret)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (secret.Length != WebhookSignature.SecretBytes) throw new ArgumentException("A secret has 32 bytes.", nameof(secret));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var envelope = new byte[HeaderLength + secret.Length];
            envelope[0] = FormatVersion;
            RandomNumberGenerator.Fill(envelope.AsSpan(1, NonceLength));
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(envelope.AsSpan(1, NonceLength), secret, envelope.AsSpan(HeaderLength),
                envelope.AsSpan(1 + NonceLength, TagLength), AssociatedData(context));
            return new(keyId, envelope);
        }
    }

    public byte[] Unprotect(WebhookSecretContext context, ProtectedWebhookSecret value)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(value);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var envelope = value.Envelope;
            if (value.KeyId != keyId || envelope.Length != HeaderLength + WebhookSignature.SecretBytes || envelope[0] != FormatVersion)
                throw new CryptographicException("Webhook secret could not be authenticated.");
            var secret = new byte[WebhookSignature.SecretBytes];
            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(envelope.AsSpan(1, NonceLength), envelope.AsSpan(HeaderLength),
                    envelope.AsSpan(1 + NonceLength, TagLength), secret, AssociatedData(context));
                return secret;
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(secret);
                throw new CryptographicException("Webhook secret could not be authenticated.");
            }
        }
    }

    // Length-prefixed fields, so no value can be moved into its neighbour.
    private byte[] AssociatedData(WebhookSecretContext context)
    {
        using var data = new MemoryStream();
        foreach (var value in new[] { "rystem-webhook-secret-v1", keyId, context.TenantId.ToString("N"),
            context.EndpointId.ToString("N"), context.SecretId.ToString("N") })
        {
            var bytes = Encoding.UTF8.GetBytes(value);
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
