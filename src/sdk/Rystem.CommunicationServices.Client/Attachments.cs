using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Client;

/// <summary>A file of a message: one to upload, read from where it is each time it is needed, or an upload made
/// before. The client reads a source once to measure it and once for every upload request, so a source gives a new
/// stream each time; it is never held in memory by the client. An attachment can be used by several messages.</summary>
public sealed class EmailAttachment
{
    private const string Binary = "application/octet-stream";

    private EmailAttachment(string? fileName, string? mediaType, Func<CancellationToken, ValueTask<Stream>>? open, Guid? uploadId) =>
        (FileName, MediaType, Open, UploadId) = (fileName, mediaType, open, uploadId);

    /// <summary>The name the recipient sees; null for an upload made before.</summary>
    public string? FileName { get; }

    /// <summary>The media type, <c>type/subtype</c>; null for an upload made before.</summary>
    public string? MediaType { get; }

    /// <summary>The upload made before, or null for a file to upload.</summary>
    public Guid? UploadId { get; }

    internal Func<CancellationToken, ValueTask<Stream>>? Open { get; }

    /// <summary>A file on disk, opened when the message is sent.</summary>
    /// <param name="path">Where it is.</param>
    /// <param name="mediaType">Its media type; <c>application/octet-stream</c> when not given.</param>
    /// <param name="fileName">The name the recipient sees, when not the one on disk.</param>
    public static EmailAttachment FromFile(string path, string? mediaType = null, string? fileName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Source(fileName ?? Path.GetFileName(path), mediaType, _ => new(new FileStream(path, FileMode.Open,
            FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan)));
    }

    /// <summary>Bytes in memory. They are not copied: do not change them while the message is being sent.</summary>
    public static EmailAttachment FromBytes(string fileName, ReadOnlyMemory<byte> content, string? mediaType = null)
    {
        if (content.IsEmpty) throw new ArgumentException("An attachment cannot be empty.", nameof(content));
        var bytes = MemoryMarshal.TryGetArray(content, out var segment) ? segment : new(content.ToArray());
        return Source(fileName, mediaType, _ => new(new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false)));
    }

    /// <summary>A stream that can be asked for again: every call returns a new one with the same bytes, from their
    /// start. It need not be seekable. The client disposes it.</summary>
    public static EmailAttachment FromStream(string fileName, Func<Stream> open, string? mediaType = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        return Source(fileName, mediaType, _ => new(open()));
    }

    /// <summary>A stream that can be asked for again, opened asynchronously.</summary>
    public static EmailAttachment FromStream(string fileName, Func<CancellationToken, Task<Stream>> open, string? mediaType = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        return Source(fileName, mediaType, async ct => await open(ct).ConfigureAwait(false));
    }

    /// <summary>An upload made before with the same API key and sender, still ready.</summary>
    public static EmailAttachment FromUpload(Guid uploadId) => uploadId == Guid.Empty
        ? throw new ArgumentException("An upload has an identifier.", nameof(uploadId))
        : new(null, null, null, uploadId);

    private static EmailAttachment Source(string fileName, string? mediaType, Func<CancellationToken, ValueTask<Stream>> open)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var type = mediaType ?? Binary;
        if (!MediaTypeHeaderValue.TryParse(type, out var parsed) || parsed.MediaType != type)
            throw new ArgumentException("A media type is type/subtype, without parameters.", nameof(mediaType));
        return new(fileName, type, open, null);
    }

    /// <summary>Names nothing: a file name can be personal data.</summary>
    public override string ToString() => "EmailAttachment [redacted]";
}

/// <summary>One attachment of one operation: what was measured of it and the streams opened for it.</summary>
internal sealed class SourceFile(EmailAttachment attachment, int? position)
{
    public const int BufferSize = 64 * 1024;
    // The count the published description of the send route allows.
    public const int MaximumPerMessage = 20;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private Stream? last;

    public EmailAttachment Attachment { get; } = attachment;
    public int? Position { get; } = position;
    public long Length { get; private set; }
    public byte[] Sha256 { get; private set; } = [];

    private string Name => Position is { } index
        ? FormattableString.Invariant($"The attachment at position {index}")
        : "The attachment";

    public static SourceFile[] From(IReadOnlyList<EmailAttachment>? attachments)
    {
        if (attachments is null) return [];
        if (attachments.Count > MaximumPerMessage)
            throw new ArgumentException($"A message has at most {MaximumPerMessage} attachments.", nameof(attachments));
        var uploads = new HashSet<Guid>();
        return attachments.Select((attachment, index) =>
        {
            ArgumentNullException.ThrowIfNull(attachment, nameof(attachments));
            if (attachment.UploadId is { } id && !uploads.Add(id))
                throw new ArgumentException("A message names an upload once.", nameof(attachments));
            var file = new SourceFile(attachment, index);
            file.RequireName();
            return file;
        }).ToArray();
    }

    public void RequireName()
    {
        try { StrictUtf8.GetByteCount(Attachment.FileName ?? ""); }
        catch (EncoderFallbackException) { throw new ArgumentException($"{Name} has a name that is not valid Unicode."); }
    }

    public async ValueTask<Stream> OpenAsync(CancellationToken ct)
    {
        var stream = await Attachment.Open!(ct).ConfigureAwait(false);
        if (stream is null || ReferenceEquals(stream, last))
            throw new InvalidOperationException(
                $"{Name} gave no new stream: its source must return a new one, from the start, every time.");
        return last = stream;
    }

    /// <summary>Reads it once, so that its length and digest are known before anything is sent.</summary>
    public async Task MeasureAsync(CancellationToken ct)
    {
        if (Attachment.UploadId is not null) return;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var stream = await OpenAsync(ct).ConfigureAwait(false);
            await using var owned = stream.ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                length += read;
            }
            if (length == 0) throw new ArgumentException($"{Name} is empty.");
            (Length, Sha256) = (length, hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public Exception Changed() => new InvalidOperationException($"{Name} changed while it was being sent.");

    /// <summary>The same message key and position give the same upload key, so that a repeated operation finds the
    /// uploads it had finished.</summary>
    public static string UploadKey(string messageKey, int position) => "u." + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{messageKey}\n{position}"))));
}

/// <summary>The body of one upload request. Every time it is written it is read from a new stream of the source, so
/// that a request sent again carries the same bytes.</summary>
internal sealed class AttachmentContent(Stream opened, SourceFile file) : HttpContent, ICountedContent
{
    // Opened before the request left, so that a source that cannot be opened stops it there.
    private Stream? first = opened;

    public int Sends { get; private set; }

    /// <summary>Why the source could not be sent: a failure of the caller, not of the network.</summary>
    public Exception? Fault { get; private set; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        Sends++;
        Fault = null;
        var source = Interlocked.Exchange(ref first, null) ??
            await FromSourceAsync(() => file.OpenAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        await using var owned = source.ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(SourceFile.BufferSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long done = 0; done < file.Length;)
            {
                var wanted = buffer.AsMemory(0, (int)Math.Min(buffer.Length, file.Length - done));
                var read = await FromSourceAsync(() => source.ReadAsync(wanted, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) throw Fault = file.Changed();
                hash.AppendData(buffer, 0, read);
                done += read;
                // The last piece leaves only when the whole is known to be what was announced.
                if (done == file.Length &&
                    (await FromSourceAsync(() => source.ReadAsync(new byte[1], cancellationToken), cancellationToken)
                        .ConfigureAwait(false) != 0 || !hash.GetHashAndReset().AsSpan().SequenceEqual(file.Sha256)))
                    throw Fault = file.Changed();
                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async ValueTask<T> FromSourceAsync<T>(Func<ValueTask<T>> ask, CancellationToken ct)
    {
        try { return await ask().ConfigureAwait(false); }
        // A source stopped because the request ran out of time or was cancelled may say so in its own way.
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            Fault = ex;
            throw;
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = file.Length;
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) first?.Dispose();
        base.Dispose(disposing);
    }
}
