using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Rystem.CommunicationServices.Business.Storage;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>Trusted preconfigured private container; never creates containers or grants access.</summary>
public sealed class AzureBlobArtifactStore : ImmutableArtifactStore
{
    private readonly BlobContainerClient container;

    public AzureBlobArtifactStore(BlobContainerClient container)
    {
        ArgumentNullException.ThrowIfNull(container);
        if(container.Uri.Scheme!=Uri.UriSchemeHttps)
            throw new ArgumentException("Artifact storage requires HTTPS.");
        this.container=container;
    }

    protected override async Task<bool> TryCreateAsync(ArtifactKey key,byte[] encrypted,CancellationToken ct)
    {
        using var stream=new MemoryStream(encrypted,writable:false);
        try
        {
            await container.GetBlobClient(ObjectName(key)).UploadAsync(stream,new BlobUploadOptions
            {
                Conditions=new BlobRequestConditions{IfNoneMatch=ETag.All},
                HttpHeaders=new BlobHttpHeaders{ContentType="application/octet-stream"},
                TransferOptions=new StorageTransferOptions
                {
                    InitialTransferSize=ArtifactReference.MaximumBytes,
                    MaximumTransferSize=ArtifactReference.MaximumBytes,
                    MaximumConcurrency=1
                }
            },ct);
            return true;
        }
        catch(RequestFailedException ex) when(ex.Status==412 || ex.Status==409 && ex.ErrorCode=="BlobAlreadyExists")
        {
            return false;
        }
        catch(RequestFailedException)
        {
            throw new InvalidOperationException("Artifact publication failed; retry exact identity and bytes.");
        }
    }

    protected override async Task<byte[]> ReadCoreAsync(ArtifactKey key,int length,CancellationToken ct)
    {
        try
        {
            var response=await container.GetBlobClient(ObjectName(key)).DownloadStreamingAsync(cancellationToken:ct);
            using var download=response.Value;
            if(download.Details.ContentLength!=length)
                throw new InvalidOperationException("Artifact length mismatch.");
            return await ReadExactAsync(download.Content,length,ct);
        }
        catch(RequestFailedException)
        {
            throw new InvalidOperationException("Artifact read failed.");
        }
    }
}
