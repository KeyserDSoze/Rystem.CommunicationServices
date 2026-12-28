using System.Globalization;

namespace Rystem.CommunicationServices.Client;

/// <summary>Files uploaded before the messages that name them. <see cref="IRystemEmailClient.SendAsync"/> does this by
/// itself; use these to upload once and send several times, or to manage uploads.</summary>
public interface IRystemUploadClient
{
    /// <summary>Uploads one file. It stays usable by this API key and sender until it expires, after 24 hours unless the
    /// service says otherwise.</summary>
    /// <param name="sender">The sender the file will be sent from.</param>
    /// <param name="attachment">A file, bytes or stream source.</param>
    /// <param name="idempotencyKey">The same key and file give the same upload.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<StagedUpload> UploadAsync(UploadSender sender, EmailAttachment attachment, string idempotencyKey,
        CancellationToken cancellationToken = default);

    /// <summary>An upload of this API key, or null when there is none.</summary>
    Task<StagedUpload?> GetUploadAsync(Guid uploadId, CancellationToken cancellationToken = default);

    /// <summary>Deletes an upload: no new message can name the file afterwards; accepted messages keep it. It is safe to
    /// repeat.</summary>
    /// <returns>True when the service deleted it; false when it has no upload of this API key with that identifier,
    /// because it never had one or has cleaned it up.</returns>
    Task<bool> DeleteUploadAsync(Guid uploadId, CancellationToken cancellationToken = default);
}

/// <summary>Who a file will be sent from: the same identifier and address as the message.</summary>
public sealed class UploadSender
{
    /// <summary>A sender of the organization.</summary>
    public UploadSender(Guid senderId, string from)
    {
        ArgumentException.ThrowIfNullOrEmpty(from);
        HeaderFrom = Ascii(from) ?? throw new ArgumentException(
            "From is not an address with an ASCII local part and a domain name.", nameof(from));
        (SenderId, From) = (senderId, from);
    }

    /// <summary>The sender identifier.</summary>
    public Guid SenderId { get; }

    /// <summary>The address of that sender.</summary>
    public string From { get; }

    internal string HeaderFrom { get; }

    // The address travels in a header, which is ASCII: an international domain travels in its ASCII form.
    private static string? Ascii(string from)
    {
        if (!Printable(from))
        {
            var at = from.LastIndexOf('@');
            if (at < 0) return null;
            try { from = from[..(at + 1)] + new IdnMapping().GetAscii(from[(at + 1)..]); }
            catch (ArgumentException) { return null; }
        }
        return Printable(from) ? from : null;
    }

    private static bool Printable(string value) => value.All(c => c is >= ' ' and < '\u007f');
}

/// <summary>Where an upload is. Values a newer service adds are <see cref="Unknown"/>.</summary>
public enum UploadState
{
    /// <summary>A state this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>Its bytes are arriving.</summary>
    Receiving,
    /// <summary>It can be named by a message.</summary>
    Ready,
    /// <summary>Refused by the virus check.</summary>
    Rejected,
    /// <summary>Too old to be named by a new message.</summary>
    Expired,
    /// <summary>Deleted.</summary>
    Deleted
}

/// <summary>The result of the virus check.</summary>
public enum ScanVerdict
{
    /// <summary>A result this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>No threat found.</summary>
    Clean,
    /// <summary>The organization does not require the check.</summary>
    NotScanned,
    /// <summary>A threat was found.</summary>
    Infected
}

/// <summary>An upload as the service describes it. It never carries the name of the file.</summary>
public sealed class StagedUpload
{
    /// <summary>The identifier a message names.</summary>
    public required Guid UploadId { get; init; }

    /// <summary>The typed state.</summary>
    public UploadState State { get; init; }

    /// <summary>The state as the service wrote it.</summary>
    public required string RawState { get; init; }

    /// <summary>Bytes.</summary>
    public long Length { get; init; }

    /// <summary>SHA-256 of the file, lower-case hexadecimal.</summary>
    public required string Sha256 { get; init; }

    /// <summary>The typed check result; null while there is none.</summary>
    public ScanVerdict? Scan { get; init; }

    /// <summary>The check result as the service wrote it.</summary>
    public string? RawScan { get; init; }

    /// <summary>After this no new message can name it.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>True when an upload request was answered with an upload made before under the same key.</summary>
    public bool Duplicate { get; init; }
}
