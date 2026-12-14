using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Rystem.CommunicationServices.Business.Storage;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>Trusted explicitly configured S3 client and private bucket.
/// Requires the provider to implement conditional PutObject atomically.</summary>
public sealed class S3ArtifactStore : ImmutableArtifactStore, IDisposable
{
    private readonly IAmazonS3 client;
    private readonly string bucket;
    private readonly bool ownsClient;
    private int disposed;

    public S3ArtifactStore(IAmazonS3 client,string bucket,bool ownsClient=false)
    {
        ArgumentNullException.ThrowIfNull(client);
        if(client.Config is not AmazonS3Config config || config.UseHttp ||
            (!string.IsNullOrEmpty(config.ServiceURL) &&
                (!Uri.TryCreate(config.ServiceURL,UriKind.Absolute,out var endpoint) || endpoint.Scheme!=Uri.UriSchemeHttps)))
            throw new ArgumentException("Artifact storage requires HTTPS.");
        if(bucket is not {Length:>=3 and <=63} || bucket[0] is not (>= 'a' and <= 'z' or >= '0' and <= '9') ||
            bucket[^1] is not (>= 'a' and <= 'z' or >= '0' and <= '9') ||
            bucket.Any(c=>c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')) ||
            bucket.Contains("..",StringComparison.Ordinal) || IPAddress.TryParse(bucket,out _))
            throw new ArgumentException("Explicit private storage bucket required.");
        this.client=client;
        this.bucket=bucket;
        this.ownsClient=ownsClient;
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)==0 && ownsClient) client.Dispose();
    }

    protected override async Task<bool> TryCreateAsync(ArtifactKey key,byte[] encrypted,CancellationToken ct)
    {
        using var stream=new MemoryStream(encrypted,writable:false);
        try
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName=bucket,Key=ObjectName(key),InputStream=stream,
                ContentType="application/octet-stream",IfNoneMatch="*",AutoCloseStream=false
            },ct);
            return true;
        }
        catch(AmazonS3Exception ex) when(ex.StatusCode==HttpStatusCode.PreconditionFailed)
        {
            return false;
        }
        catch(AmazonS3Exception)
        {
            // 409 concurrency conflict is not proof of an existing object.
            throw new InvalidOperationException("Artifact publication failed; retry exact identity and bytes.");
        }
    }

    protected override async Task<byte[]> ReadCoreAsync(ArtifactKey key,int length,CancellationToken ct)
    {
        try
        {
            using var response=await client.GetObjectAsync(new GetObjectRequest{BucketName=bucket,Key=ObjectName(key)},ct);
            if(response.ContentLength!=length) throw new InvalidOperationException("Artifact length mismatch.");
            return await ReadExactAsync(response.ResponseStream,length,ct);
        }
        catch(AmazonS3Exception)
        {
            throw new InvalidOperationException("Artifact read failed.");
        }
    }
}
