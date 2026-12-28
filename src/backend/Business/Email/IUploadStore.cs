using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

public enum UploadState { Receiving, Ready, Rejected, Deleted, Expired }

/// <summary>A staged upload as its owner sees it (001). Scan is "clean", "not_scanned" or "infected", and null while
/// receiving.</summary>
public sealed record StagedUpload(Guid Id, UploadState State, long Length, string Sha256, string? Scan,
    DateTimeOffset ExpiresAt);

public enum UploadReservationStatus { Denied, Reserved, Duplicate, Conflict, InProgress, Disabled, TooLarge, QuotaExceeded, Infected }

/// <summary>Upload is the new or repeated one; ScanRequired is the policy read with the reservation.</summary>
public sealed record UploadReservation(UploadReservationStatus Status, StagedUpload? Upload = null, bool ScanRequired = false);

public interface IUploadStore
{
    /// <summary>Takes quota and records the object before anything is written, under the organization's lock.</summary>
    Task<UploadReservation> ReserveAsync(ApiKeySendFence fence, string idempotencyKey, byte[] requestSha256, Guid uploadId,
        AttachmentDescriptor file, int lifetimeHours, CancellationToken ct);

    /// <returns>False when the upload was deleted or took too long.</returns>
    Task<bool> CompleteAsync(Guid tenantId, Guid uploadId, byte[] envelope, bool scanned, CancellationToken ct);

    Task RejectInfectedAsync(Guid tenantId, Guid uploadId, CancellationToken ct);

    /// <summary>Forgets a failed attempt, or leaves it for cleanup when its object may still exist.</summary>
    /// <returns>False when the upload is not a failed attempt: its object is not to be touched.</returns>
    Task<bool> ReleaseAsync(Guid tenantId, Guid uploadId, bool objectRemoved, CancellationToken ct);

    Task<StagedUpload?> ReadAsync(Guid tenantId, Guid keyId, Guid uploadId, CancellationToken ct);

    Task<bool> DeleteAsync(Guid tenantId, Guid keyId, Guid uploadId, CancellationToken ct);
}
