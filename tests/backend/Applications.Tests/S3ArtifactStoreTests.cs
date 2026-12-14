using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Rystem.CommunicationServices.Business.Storage;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class S3ArtifactStoreTests
{
    private sealed class RecordingClient(string url):AmazonS3Client(new BasicAWSCredentials("synthetic","synthetic"),
        new AmazonS3Config{ServiceURL=url,ForcePathStyle=true,AuthenticationRegion="us-east-1"})
    {
        public PutObjectRequest? Request;
        public byte[]? Bytes;
        public HttpStatusCode? Error;
        public byte[] ReadBytes=[1,2,3];
        public int? DeclaredLength;
        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request,CancellationToken cancellationToken=default)
        {
            Request=request;
            using var copy=new MemoryStream();
            await request.InputStream.CopyToAsync(copy,cancellationToken);
            Bytes=copy.ToArray();
            if(Error is { } status)
                throw new AmazonS3Exception("synthetic private detail"){StatusCode=status};
            return new PutObjectResponse();
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request,CancellationToken cancellationToken=default)
        {
            Assert.Equal(Request!.BucketName,request.BucketName);
            Assert.Equal(Request.Key,request.Key);
            return Task.FromResult(new GetObjectResponse
            {
                ContentLength=DeclaredLength??ReadBytes.Length,
                ResponseStream=new MemoryStream(ReadBytes,writable:false)
            });
        }
    }

    [Fact]
    public async Task Conditional_write_exact_retry_and_bounded_verified_read()
    {
        using var client=new RecordingClient("https://storage.example.test");
        var store=new S3ArtifactStore(client,"private-artifacts");
        var key=new ArtifactKey(Guid.NewGuid(),Guid.NewGuid());
        byte[] bytes=[1,2,3];
        var first=await store.PutAsync(key,bytes,CancellationToken.None);
        Assert.True(first.Stored);
        Assert.Equal("*",client.Request!.IfNoneMatch);
        Assert.Equal($"v1/{key.TenantId:N}/{key.ObjectId:N}.artifact",client.Request.Key);
        Assert.Equal(bytes,client.Bytes);
        Assert.Equal(bytes,await store.ReadAsync(first.Reference,CancellationToken.None));
        client.Error=HttpStatusCode.PreconditionFailed;
        Assert.False((await store.PutAsync(key,bytes,CancellationToken.None)).Stored);
        client.ReadBytes=[3,2,1];
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.PutAsync(key,bytes,CancellationToken.None));
        client.ReadBytes=[1,2,3,4];
        client.DeclaredLength=3;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.ReadAsync(first.Reference,CancellationToken.None));
        client.Error=HttpStatusCode.Conflict;
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>store.PutAsync(key,bytes,CancellationToken.None));
        Assert.DoesNotContain("synthetic private detail",error.ToString(),StringComparison.Ordinal);
        using var insecure=new RecordingClient("http://storage.example.test");
        Assert.Throws<ArgumentException>(()=>new S3ArtifactStore(insecure,"private-artifacts"));
    }
}
