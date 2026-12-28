using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Azure.Storage;
using Azure.Storage.Blobs;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The content store against a real S3-compatible server and the Azure Blob emulator, when
/// tools/content/run-object-store-lab.sh names them in TEST_S3_ENDPOINT and TEST_BLOB_ENDPOINT.</summary>
public sealed class ContentBackendLabTests
{
    private const string Bucket = "content-lab";
    private const int Part = 8 * 1024 * 1024;
    private static CancellationToken Ct => CancellationToken.None;

    private static async Task<IContentObjectBackend?> BackendAsync(string kind)
    {
        if (Environment.GetEnvironmentVariable(kind == "s3" ? "TEST_S3_ENDPOINT" : "TEST_BLOB_ENDPOINT")
            is not { Length: > 0 } endpoint) return null;
        if (kind == "s3")
        {
            var client = new AmazonS3Client(new BasicAWSCredentials("lab-access", "lab-secret-key"),
                new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
            if ((await client.ListBucketsAsync(Ct)).Buckets?.Any(x => x.BucketName == Bucket) != true)
                await client.PutBucketAsync(Bucket, Ct);
            return new S3ContentBackend(client, Bucket);
        }
        // The emulator's account of this run.
        var container = new BlobContainerClient(new Uri(endpoint + "/" + Bucket), new StorageSharedKeyCredential(
            "contentlab", Environment.GetEnvironmentVariable("TEST_BLOB_KEY")));
        await container.CreateIfNotExistsAsync(cancellationToken: Ct);
        return new AzureBlobContentBackend(container);
    }

    private static async Task<byte[]> ReadAsync(IContentStore store, ContentReference reference, long offset = 0)
    {
        await using var stream = await store.OpenReadAsync(reference, offset, Ct);
        var result = new MemoryStream();
        await stream.CopyToAsync(result, Ct);
        return result.ToArray();
    }

    [Theory]
    [InlineData("s3")]
    [InlineData("blob")]
    public async Task A_real_store_keeps_content_once_reads_it_from_anywhere_and_forgets_it(string kind)
    {
        if (await BackendAsync(kind) is not { } backend) return;
        var store = new EncryptedContentStore(backend, new ContentKeys("k1",
            new Dictionary<string, byte[]> { ["k1"] = RandomNumberGenerator.GetBytes(32) }));
        // Around one part of an upload, and the largest file.
        foreach (var length in new[] { 1, 65536, Part - 4096, Part + 1, 52_428_800 })
        {
            var data = RandomNumberGenerator.GetBytes(length);
            var key = new ContentKey(Guid.NewGuid(), Guid.NewGuid());
            var reference = await store.PutAsync(key, new MemoryStream(data), length, Ct);
            Assert.Equal(data, await ReadAsync(store, reference));
            Assert.Equal(data[(length / 2)..], await ReadAsync(store, reference, length / 2));
            Assert.Empty(await ReadAsync(store, reference, length));
            // Never replaced, whether the second writer sends one request or several parts.
            foreach (var other in new[] { 10, Part + 10 })
                await Assert.ThrowsAsync<ContentUnavailableException>(() =>
                    store.PutAsync(key, new MemoryStream(new byte[other]), other, Ct));
            Assert.Equal(data, await ReadAsync(store, reference));
            await store.DeleteAsync(key, Ct);
            await store.DeleteAsync(key, Ct);
            await Assert.ThrowsAsync<ContentIntegrityException>(() => ReadAsync(store, reference));
        }
    }

    [Theory]
    [InlineData("s3")]
    [InlineData("blob")]
    public async Task A_real_store_keeps_nothing_of_content_larger_than_allowed(string kind)
    {
        if (await BackendAsync(kind) is not { } backend) return;
        var store = new EncryptedContentStore(backend, new ContentKeys("k1",
            new Dictionary<string, byte[]> { ["k1"] = RandomNumberGenerator.GetBytes(32) }));
        var key = new ContentKey(Guid.NewGuid(), Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.PutAsync(key, new MemoryStream(new byte[2 * Part]), Part + 100, Ct));
        Assert.Null(await backend.OpenAsync($"content/v1/{key.TenantId:N}/{key.ContentId:N}", 0, Ct));
    }
}
