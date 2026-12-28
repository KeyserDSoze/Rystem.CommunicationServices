using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

public enum UploadStatus
{
    Denied, Created, Duplicate, Conflict, InProgress, Disabled, TooLarge, QuotaExceeded, MalwareDetected,
    ContentMismatch, ScannerUnavailable, StorageUnavailable, Gone
}

public sealed record UploadResult(UploadStatus Status, StagedUpload? Upload = null);

/// <summary>One file received, stored, checked and made referable (001-US-02). The bytes are streamed: the store
/// encrypts them as they arrive and the scanner reads the stored copy back.</summary>
public sealed class UploadService(IUploadStore store, IContentStore content, IContentScanner scanner, int lifetimeHours)
{
    private const string Tag = "rystem.email.upload.v1";
    private static readonly TimeSpan CleanupTime = TimeSpan.FromSeconds(10);

    /// <summary>What a repeated idempotency key must match: sender, mailbox and the declared file.</summary>
    public static byte[] RequestSha256(Guid senderId, string from, AttachmentDescriptor file)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var value in new[] { Tag, senderId.ToString("N"), from })
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        hash.AppendData(file.Digest());
        return hash.GetHashAndReset();
    }

    public async Task<UploadResult> UploadAsync(ApiKeySendFence fence, string idempotencyKey, AttachmentDescriptor file,
        Stream body, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var reservation = await store.ReserveAsync(fence, idempotencyKey, RequestSha256(fence.SenderId, fence.Address, file),
            id, file, lifetimeHours, ct);
        if (reservation.Status != UploadReservationStatus.Reserved)
            return new(reservation.Status switch
            {
                UploadReservationStatus.Duplicate => UploadStatus.Duplicate,
                UploadReservationStatus.Conflict => UploadStatus.Conflict,
                UploadReservationStatus.InProgress => UploadStatus.InProgress,
                UploadReservationStatus.Disabled => UploadStatus.Disabled,
                UploadReservationStatus.TooLarge => UploadStatus.TooLarge,
                UploadReservationStatus.QuotaExceeded => UploadStatus.QuotaExceeded,
                UploadReservationStatus.Infected => UploadStatus.MalwareDetected,
                _ => UploadStatus.Denied
            }, reservation.Upload);
        var key = new ContentKey(fence.TenantId, id);
        var received = new ClientBody(body);
        var settled = false;
        try
        {
            var reference = await content.PutAsync(key, received, file.Length, ct);
            if (reference.Length != file.Length || !string.Equals(reference.Sha256, file.Sha256, StringComparison.Ordinal))
                return new(UploadStatus.ContentMismatch);
            if (reservation.ScanRequired)
            {
                await using var stored = await content.OpenReadAsync(reference, 0, ct);
                switch (await scanner.ScanAsync(stored, ct))
                {
                    case ContentScanOutcome.Clean:
                        break;
                    case ContentScanOutcome.Infected:
                        await store.RejectInfectedAsync(fence.TenantId, id, ct);
                        settled = true;
                        await RemoveAsync(key);
                        return new(UploadStatus.MalwareDetected);
                    default:
                        return new(UploadStatus.ScannerUnavailable);
                }
            }
            if (!await store.CompleteAsync(fence.TenantId, id, reference.Envelope, reservation.ScanRequired, ct))
                return new(UploadStatus.Gone);
            settled = true;
            return new(UploadStatus.Created, reservation.Upload! with
            {
                State = UploadState.Ready, Scan = reservation.ScanRequired ? "clean" : "not_scanned"
            });
        }
        // The body ended early, broke off or is longer than announced.
        catch (Exception ex) when (received.Broken && ex is not OperationCanceledException || ex is ArgumentException)
        {
            return new(UploadStatus.ContentMismatch);
        }
        catch (Exception ex) when (ex is ContentUnavailableException or ContentIntegrityException)
        {
            return new(UploadStatus.StorageUnavailable);
        }
        finally
        {
            if (!settled) await ForgetAsync(key);
        }
    }

    /// <summary>The database is asked first, because the answer to a completion may have been lost: the object goes
    /// only when the record is a failed attempt, now marked to be deleted. When the database cannot be reached both
    /// stay, and an upload left receiving is cleaned up after fifteen minutes.</summary>
    private async Task ForgetAsync(ContentKey key)
    {
        try
        {
            if (await ReleaseAsync(key, objectRemoved: false) && await RemoveAsync(key))
                await ReleaseAsync(key, objectRemoved: true);
        }
        catch (Exception) { }
    }

    private async Task<bool> ReleaseAsync(ContentKey key, bool objectRemoved)
    {
        using var deadline = new CancellationTokenSource(CleanupTime);
        return await store.ReleaseAsync(key.TenantId, key.ContentId, objectRemoved, deadline.Token);
    }

    public Task<StagedUpload?> ReadAsync(AuthenticatedApiKey identity, Guid uploadId, CancellationToken ct) =>
        store.ReadAsync(identity.TenantId, identity.KeyId, uploadId, ct);

    public Task<bool> DeleteAsync(AuthenticatedApiKey identity, Guid uploadId, CancellationToken ct) =>
        store.DeleteAsync(identity.TenantId, identity.KeyId, uploadId, ct);

    private async Task<bool> RemoveAsync(ContentKey key)
    {
        using var deadline = new CancellationTokenSource(CleanupTime);
        try
        {
            await content.DeleteAsync(key, deadline.Token);
            return true;
        }
        catch (Exception ex) when (ex is ContentUnavailableException or OperationCanceledException) { return false; }
    }

    /// <summary>Tells a failure of the caller's connection apart from one of the store.</summary>
    private sealed class ClientBody(Stream source) : Stream
    {
        public bool Broken { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { return await source.ReadAsync(buffer, ct); }
            catch (Exception) { Broken = true; throw; }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }
}
