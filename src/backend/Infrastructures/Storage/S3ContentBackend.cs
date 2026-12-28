using System.Buffers;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>A private bucket of an S3-compatible server that honours "If-None-Match: *" when an object is published,
/// in one request or at the end of a multipart upload. The bucket needs a lifecycle rule that aborts incomplete
/// multipart uploads, for those a killed process leaves behind.</summary>
public sealed class S3ContentBackend : IContentObjectBackend
{
    private const int PartBytes = 8 * 1024 * 1024;
    private const string Binary = "application/octet-stream", CreateOnly = "*";
    private readonly IAmazonS3 client;
    private readonly string bucket;

    public S3ContentBackend(IAmazonS3 client, string bucket)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.Config is not AmazonS3Config config || config.UseHttp || !string.IsNullOrEmpty(config.ServiceURL) &&
            (!Uri.TryCreate(config.ServiceURL, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Content storage requires HTTPS.");
        if (bucket is not { Length: >= 3 and <= 63 } || bucket.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('-' or '.')))
            throw new ArgumentException("Content storage requires a bucket name.");
        this.client = client;
        this.bucket = bucket;
    }

    public async Task PutAsync(string name, Stream ciphertext, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(PartBytes);
        string? upload = null;
        try
        {
            var length = await FillAsync(ciphertext, buffer, ct);
            if (length < PartBytes)
            {
                await CallAsync(() => client.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = bucket, Key = name, ContentType = Binary, IfNoneMatch = CreateOnly,
                    InputStream = new MemoryStream(buffer, 0, length, writable: false)
                }, ct), ct);
                return;
            }
            upload = (await CallAsync(() => client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
                { BucketName = bucket, Key = name, ContentType = Binary }, ct), ct)).UploadId;
            var parts = new List<PartETag>();
            for (var number = 1; length > 0; number++)
            {
                var request = new UploadPartRequest
                {
                    BucketName = bucket, Key = name, UploadId = upload, PartNumber = number, PartSize = length,
                    InputStream = new MemoryStream(buffer, 0, length, writable: false)
                };
                parts.Add(new PartETag(number, (await CallAsync(() => client.UploadPartAsync(request, ct), ct)).ETag));
                length = await FillAsync(ciphertext, buffer, ct);
            }
            await CallAsync(() => client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
                { BucketName = bucket, Key = name, UploadId = upload, PartETags = parts, IfNoneMatch = CreateOnly }, ct), ct);
            upload = null;
        }
        finally
        {
            if (upload is not null) await AbortAsync(name, upload);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<Stream?> OpenAsync(string name, long offset, CancellationToken ct)
    {
        var request = new GetObjectRequest { BucketName = bucket, Key = name };
        if (offset > 0) request.ByteRange = new ByteRange("bytes=" + offset + "-");
        try { return (await client.GetObjectAsync(request, ct)).ResponseStream; }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode == "NoSuchKey") { return null; }
        // The offset is the end of the object.
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { return new MemoryStream(); }
        catch (Exception ex) when (Unavailable(ex, ct)) { throw new ContentUnavailableException(); }
    }

    public Task DeleteAsync(string name, CancellationToken ct) =>
        CallAsync(() => client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = name }, ct), ct);

    private static async Task<int> FillAsync(Stream source, byte[] buffer, CancellationToken ct) =>
        await source.ReadAtLeastAsync(buffer.AsMemory(0, PartBytes), PartBytes, throwOnEndOfStream: false, ct);

    // What the source throws stays its own: only the calls to the store become "unavailable".
    private static async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try { return await call(); }
        catch (Exception ex) when (Unavailable(ex, ct)) { throw new ContentUnavailableException(); }
    }

    private static bool Unavailable(Exception ex, CancellationToken ct) =>
        ex is AmazonServiceException or AmazonClientException or HttpRequestException or IOException
        || ex is OperationCanceledException && !ct.IsCancellationRequested;

    private async Task AbortAsync(string name, string upload)
    {
        try
        {
            await client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                { BucketName = bucket, Key = name, UploadId = upload }, CancellationToken.None);
        }
        // The bucket's lifecycle rule removes what could not be removed now.
        catch (Exception ex) when (Unavailable(ex, CancellationToken.None)) { }
    }
}
