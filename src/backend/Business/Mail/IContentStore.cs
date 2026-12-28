namespace Rystem.CommunicationServices.Business.Mail;

public readonly record struct ContentKey(Guid TenantId, Guid ContentId);

/// <param name="Length">Plaintext octets.</param>
/// <param name="Sha256">Lower-case hex digest of the plaintext.</param>
/// <param name="Envelope">Opaque protection data (format, key ID, wrapped data key), at most 256 bytes.</param>
public sealed record ContentReference(ContentKey Key, long Length, string Sha256, byte[] Envelope)
{
    public override string ToString() => "ContentReference [redacted]";
}

/// <summary>Removing content needs no key.</summary>
public interface IContentDeleter
{
    /// <summary>Idempotent.</summary>
    Task DeleteAsync(ContentKey key, CancellationToken ct);
}

/// <summary>Immutable, tenant-scoped, encrypted content in object storage (001). The caller records the object
/// before writing it and deletes the object before the record, so no listing of the store is ever needed.</summary>
public interface IContentStore : IContentDeleter
{
    /// <summary>Create-only. Above the maximum nothing readable is left.</summary>
    Task<ContentReference> PutAsync(ContentKey key, Stream content, long maximumLength, CancellationToken ct);

    /// <summary>Plaintext from an offset. Tampering, truncation or, for a full read, a length or digest that does not
    /// match throws <see cref="ContentIntegrityException"/> while reading.</summary>
    Task<Stream> OpenReadAsync(ContentReference reference, long offset, CancellationToken ct);
}

/// <summary>Temporary: try again later. Carries no detail of the store.</summary>
public sealed class ContentUnavailableException() : Exception("The content store is not available.");

/// <summary>Permanent: the object is missing, altered or cannot be opened with the configured keys.</summary>
public sealed class ContentIntegrityException() : Exception("The stored content cannot be read.");
