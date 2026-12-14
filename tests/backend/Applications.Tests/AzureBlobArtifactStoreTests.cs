using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Rystem.CommunicationServices.Business.Storage;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class AzureBlobArtifactStoreTests
{
    private sealed class Container(string uri):BlobContainerClient(new Uri(uri))
    {
        public RecordingBlob Blob {get;}=new();
        public string? SelectedBlob {get;private set;}
        public override BlobClient GetBlobClient(string blobName)
        {
            SelectedBlob=blobName;
            return Blob;
        }
    }

    private sealed class RecordingBlob:BlobClient
    {
        public BlobUploadOptions? Options;
        public byte[]? Bytes;
        public int Error;
        public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content,BlobUploadOptions options,
            CancellationToken cancellationToken=default)
        {
            Options=options;
            using var copy=new MemoryStream();
            await content.CopyToAsync(copy,cancellationToken);
            Bytes=copy.ToArray();
            if(Error!=0) throw new RequestFailedException(Error,"synthetic private detail");
            return null!; // adapter does not inspect successful response metadata
        }
    }

    [Fact]
    public async Task Conditional_single_upload_and_private_error()
    {
        var container=new Container("https://storage.example.test/private");
        var store=new AzureBlobArtifactStore(container);
        var key=new ArtifactKey(Guid.NewGuid(),Guid.NewGuid());
        var bytes=new byte[]{1,2,3};
        Assert.True((await store.PutAsync(key,bytes,CancellationToken.None)).Stored);
        Assert.Equal($"v1/{key.TenantId:N}/{key.ObjectId:N}.artifact",container.SelectedBlob);
        Assert.Equal(ETag.All,container.Blob.Options!.Conditions.IfNoneMatch);
        Assert.Equal("application/octet-stream",container.Blob.Options.HttpHeaders.ContentType);
        Assert.Equal(bytes,container.Blob.Bytes);
        container.Blob.Error=403;
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>store.PutAsync(key,bytes,CancellationToken.None));
        Assert.DoesNotContain("synthetic private detail",error.ToString(),StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(()=>new AzureBlobArtifactStore(new Container("http://storage.example.test/private")));
    }
}
