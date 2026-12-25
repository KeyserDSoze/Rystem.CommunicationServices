using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>Operator key-encryption keys. New content uses the active one; retired keys stay readable.</summary>
public sealed class ContentKeys
{
    private readonly Dictionary<string, byte[]> keys;
    public string ActiveKeyId { get; }

    public ContentKeys(string activeKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (var (id, key) in keys)
            if (id.Length is < 1 or > 32 || !id.All(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '_' or '-') || key.Length != 32)
                throw new ArgumentException("A content key has a short ASCII ID and 32 bytes.");
        if (!keys.ContainsKey(activeKeyId)) throw new ArgumentException("The active content key is not configured.");
        ActiveKeyId = activeKeyId;
        this.keys = keys.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal);
    }

    internal byte[]? Find(string id) => keys.GetValueOrDefault(id);
}

/// <summary>The stored format (001): a random data key per object, AES-256-GCM over 64 KiB chunks whose position,
/// object and last chunk are authenticated, and the data key wrapped by an operator key in the envelope.</summary>
internal static class ContentEncryption
{
    public const int ChunkBytes = 64 * 1024, TagBytes = 16, SealedChunkBytes = ChunkBytes + TagBytes;
    private const byte Version = 1;

    public static (byte[] Envelope, byte[] DataKey, byte[] Prefix) Create(ContentKeys keys, ContentKey key)
    {
        var id = Encoding.ASCII.GetBytes(keys.ActiveKeyId);
        var dataKey = RandomNumberGenerator.GetBytes(32);
        var envelope = new byte[2 + id.Length + 4 + 12 + 32 + TagBytes];
        envelope[0] = Version;
        envelope[1] = (byte)id.Length;
        id.CopyTo(envelope, 2);
        var prefix = envelope.AsSpan(2 + id.Length, 4);
        RandomNumberGenerator.Fill(prefix);
        var nonce = envelope.AsSpan(6 + id.Length, 12);
        RandomNumberGenerator.Fill(nonce);
        using var wrap = new AesGcm(keys.Find(keys.ActiveKeyId)!, TagBytes);
        wrap.Encrypt(nonce, dataKey, envelope.AsSpan(18 + id.Length, 32), envelope.AsSpan(50 + id.Length, TagBytes),
            WrapContext(key, envelope.AsSpan(0, 6 + id.Length)));
        return (envelope, dataKey, prefix.ToArray());
    }

    public static (byte[] DataKey, byte[] Prefix) Open(ContentKeys keys, ContentKey key, byte[] envelope)
    {
        if (envelope.Length < 2 || envelope[0] != Version) throw new ContentIntegrityException();
        var length = envelope[1];
        if (envelope.Length != 66 + length) throw new ContentIntegrityException();
        var wrapping = keys.Find(Encoding.ASCII.GetString(envelope, 2, length)) ?? throw new ContentIntegrityException();
        var dataKey = new byte[32];
        try
        {
            using var wrap = new AesGcm(wrapping, TagBytes);
            wrap.Decrypt(envelope.AsSpan(6 + length, 12), envelope.AsSpan(18 + length, 32), envelope.AsSpan(50 + length, TagBytes),
                dataKey, WrapContext(key, envelope.AsSpan(0, 6 + length)));
        }
        catch (AuthenticationTagMismatchException) { throw new ContentIntegrityException(); }
        return (dataKey, envelope.AsSpan(2 + length, 4).ToArray());
    }

    private static byte[] WrapContext(ContentKey key, ReadOnlySpan<byte> header)
    {
        var context = new byte[32 + header.Length];
        key.TenantId.TryWriteBytes(context);
        key.ContentId.TryWriteBytes(context.AsSpan(16));
        header.CopyTo(context.AsSpan(32));
        return context;
    }

    public static void Seal(AesGcm cipher, byte[] prefix, ContentKey key, long index, bool final, ReadOnlySpan<byte> plain, Span<byte> output) =>
        cipher.Encrypt(Nonce(prefix, index), plain, output[..plain.Length], output.Slice(plain.Length, TagBytes), Context(key, index, final));

    public static void Open(AesGcm cipher, byte[] prefix, ContentKey key, long index, bool final, ReadOnlySpan<byte> sealedChunk, Span<byte> plain)
    {
        var length = sealedChunk.Length - TagBytes;
        if (length <= 0) throw new ContentIntegrityException();
        try { cipher.Decrypt(Nonce(prefix, index), sealedChunk[..length], sealedChunk[length..], plain[..length], Context(key, index, final)); }
        catch (AuthenticationTagMismatchException) { throw new ContentIntegrityException(); }
    }

    private static byte[] Nonce(byte[] prefix, long index)
    {
        var nonce = new byte[12];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), index);
        return nonce;
    }

    private static byte[] Context(ContentKey key, long index, bool final)
    {
        var context = new byte[42];
        context[0] = Version;
        key.TenantId.TryWriteBytes(context.AsSpan(1));
        key.ContentId.TryWriteBytes(context.AsSpan(17));
        BinaryPrimitives.WriteInt64BigEndian(context.AsSpan(33), index);
        context[41] = final ? (byte)1 : (byte)0;
        return context;
    }
}
