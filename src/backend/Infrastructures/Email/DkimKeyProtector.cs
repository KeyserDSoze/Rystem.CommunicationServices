using Rystem.CommunicationServices.Business.Email;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Storage material; HTTP contracts must use only DkimPublicKey.</summary>
public sealed class DkimProtectedKey
{
    private readonly byte[] envelope;

    public DkimProtectedKey(DkimPublicKey publicKey, string wrappingKeyId, byte[] envelope)
    {
        PublicKey = publicKey ?? throw new ArgumentNullException(nameof(publicKey));
        WrappingKeyId = wrappingKeyId ?? throw new ArgumentNullException(nameof(wrappingKeyId));
        ArgumentNullException.ThrowIfNull(envelope);
        this.envelope = envelope.ToArray();
    }

    public DkimPublicKey PublicKey { get; }
    public string WrappingKeyId { get; }

    [JsonIgnore]
    public byte[] Envelope => envelope.ToArray();
}

/// <summary>Versioned AES-256-GCM protection of generated RSA PKCS#8 private keys.</summary>
public sealed class DkimKeyProtector : IDisposable, IDkimKeyGenerator
{
    private const byte FormatVersion = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderLength = 1 + NonceLength + TagLength;
    private const int MaximumEnvelopeLength = 4096;
    private readonly object gate = new();
    private readonly string wrappingKeyId;
    private readonly byte[] wrappingKey;
    private bool disposed;

    public DkimKeyProtector(string wrappingKeyId, byte[] wrappingKey)
    {
        ArgumentNullException.ThrowIfNull(wrappingKey);
        if (wrappingKey.Length != 32 || wrappingKey.All(value => value == 0))
            throw new ArgumentException("A nonzero 256-bit wrapping key is required.", nameof(wrappingKey));
        if (string.IsNullOrEmpty(wrappingKeyId) || wrappingKeyId.Length > 64 ||
            wrappingKeyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Invalid wrapping key identifier.", nameof(wrappingKeyId));
        this.wrappingKeyId = wrappingKeyId;
        this.wrappingKey = wrappingKey.ToArray();
    }

    public DkimProtectedKey Generate(DkimKeyIdentity identity)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(identity);
            if (!identity.IsValid()) throw new ArgumentException("Invalid DKIM identity.", nameof(identity));
            using var rsa = RSA.Create(2048);
            var publicKey = new DkimPublicKey(identity, Convert.ToBase64String(rsa.ExportRSAPublicKey()));
            var privateBytes = rsa.ExportPkcs8PrivateKey();
            try
            {
                var envelope = new byte[HeaderLength + privateBytes.Length];
                envelope[0] = FormatVersion;
                RandomNumberGenerator.Fill(envelope.AsSpan(1, NonceLength));
                using var aes = new AesGcm(wrappingKey, TagLength);
                aes.Encrypt(envelope.AsSpan(1, NonceLength), privateBytes,
                    envelope.AsSpan(HeaderLength), envelope.AsSpan(1 + NonceLength, TagLength),
                    AssociatedData(publicKey, wrappingKeyId));
                return new DkimProtectedKey(publicKey, wrappingKeyId, envelope);
            }
            finally { CryptographicOperations.ZeroMemory(privateBytes); }
        }
    }

    DkimCreationMaterial IDkimKeyGenerator.Generate(DkimKeyIdentity identity)
    {
        var key = Generate(identity);
        return new DkimCreationMaterial(key.PublicKey, key.WrappingKeyId, key.Envelope);
    }

    /// <summary>Trusted signing infrastructure only. Caller owns the returned RSA handle.</summary>
    public RSA Open(DkimProtectedKey key, DkimKeyIdentity expectedIdentity)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(expectedIdentity);
            var envelope = key.Envelope;
            if (!expectedIdentity.IsValid() || key.PublicKey.Identity != expectedIdentity ||
                key.WrappingKeyId != wrappingKeyId ||
                string.IsNullOrEmpty(key.PublicKey.PublicKey) || key.PublicKey.PublicKey.Length > 1024 ||
                envelope.Length <= HeaderLength || envelope.Length > MaximumEnvelopeLength || envelope[0] != FormatVersion)
                throw new CryptographicException("Invalid DKIM key context or envelope.");
            var plaintext = new byte[envelope.Length - HeaderLength];
            RSA? rsa = null;
            try
            {
                using var aes = new AesGcm(wrappingKey, TagLength);
                aes.Decrypt(envelope.AsSpan(1, NonceLength), envelope.AsSpan(HeaderLength),
                    envelope.AsSpan(1 + NonceLength, TagLength), plaintext, AssociatedData(key.PublicKey, wrappingKeyId));
                rsa = RSA.Create();
                rsa.ImportPkcs8PrivateKey(plaintext, out var bytesRead);
                if (bytesRead != plaintext.Length || rsa.KeySize != 2048 ||
                    Convert.ToBase64String(rsa.ExportRSAPublicKey()) != key.PublicKey.PublicKey)
                    throw new CryptographicException("Private key does not match public key.");
                var result = rsa;
                rsa = null;
                return result;
            }
            catch (CryptographicException)
            {
                // Do not leak key bytes or provider-specific error details.
                throw new CryptographicException("DKIM key could not be authenticated.");
            }
            finally
            {
                rsa?.Dispose();
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private static byte[] AssociatedData(DkimPublicKey key, string wrappingId) =>
        Encoding.UTF8.GetBytes(string.Join("\n", "rystem-dkim-envelope-v1", wrappingId,
            key.Identity.TenantId.ToString("N"), key.Identity.DomainId.ToString("N"),
            key.Identity.KeyId.ToString("N"), key.Identity.DomainName, key.Identity.Selector, key.PublicKey));

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            CryptographicOperations.ZeroMemory(wrappingKey);
            disposed = true;
        }
    }
}
