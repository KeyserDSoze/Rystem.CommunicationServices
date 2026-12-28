using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Stored content in an S3-compatible bucket (001-US-02): created once, in parts when large, nothing left
/// after a failure and errors that tell nothing.</summary>
public sealed class S3ContentBackendTests
{
    private const int Part = 8 * 1024 * 1024;
    private const string Name = "content/v1/tenant/object";
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class Fake(string url = "https://storage.example.test") : AmazonS3Client(
        new BasicAWSCredentials("synthetic", "synthetic"),
        new AmazonS3Config { ServiceURL = url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" })
    {
        public readonly List<string> Calls = [];
        public readonly List<long> Parts = [];
        public readonly MemoryStream Stored = new();
        public string? Condition, Range;
        public string? FailOn;
        public Exception Failure = Refusal(HttpStatusCode.InternalServerError, "InternalError");
        /// <summary>Cancelled when the failing call is made, as a caller that gives up midway.</summary>
        public CancellationTokenSource? GivingUp;

        public static AmazonS3Exception Refusal(HttpStatusCode status, string code) =>
            new("synthetic private detail") { StatusCode = status, ErrorCode = code };

        private void Called(string call, string bucket, string key)
        {
            Assert.Equal(("private-content", Name), (bucket, key));
            Calls.Add(call);
            if (FailOn != call) return;
            GivingUp?.Cancel();
            throw Failure;
        }

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken ct = default)
        {
            Called("put", request.BucketName, request.Key);
            Condition = request.IfNoneMatch;
            await request.InputStream.CopyToAsync(Stored, ct);
            return new();
        }

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(
            InitiateMultipartUploadRequest request, CancellationToken ct = default)
        {
            Called("begin", request.BucketName, request.Key);
            return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "upload-1" });
        }

        public override async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken ct = default)
        {
            Called("part", request.BucketName, request.Key);
            Assert.Equal(("upload-1", Parts.Count + 1), (request.UploadId, request.PartNumber));
            var before = Stored.Length;
            await request.InputStream.CopyToAsync(Stored, ct);
            Parts.Add(Stored.Length - before);
            return new() { ETag = "tag" + request.PartNumber };
        }

        public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(
            CompleteMultipartUploadRequest request, CancellationToken ct = default)
        {
            Called("complete", request.BucketName, request.Key);
            Condition = request.IfNoneMatch;
            Assert.Equal(Enumerable.Range(1, Parts.Count).Select(x => "tag" + x), request.PartETags.Select(x => x.ETag));
            return Task.FromResult(new CompleteMultipartUploadResponse());
        }

        public override Task<AbortMultipartUploadResponse> AbortMultipartUploadAsync(
            AbortMultipartUploadRequest request, CancellationToken ct = default)
        {
            Called("abort", request.BucketName, request.Key);
            Assert.False(ct.IsCancellationRequested);
            return Task.FromResult(new AbortMultipartUploadResponse());
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken ct = default)
        {
            Called("get", request.BucketName, request.Key);
            Range = request.ByteRange?.FormattedByteRange;
            return Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream([1, 2, 3]) });
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken ct = default)
        {
            Called("delete", request.BucketName, request.Key);
            return Task.FromResult(new DeleteObjectResponse());
        }
    }

    /// <summary>A source that cannot seek, hands out small pieces and can break off.</summary>
    private sealed class Source(byte[] data, int breaksAt = int.MaxValue) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position >= breaksAt) throw new InvalidDataException("broken source");
            var length = Math.Min(Math.Min(count, 70_001), data.Length - position);
            Array.Copy(data, position, buffer, offset, length);
            position += length;
            return length;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(Part - 1)]
    public async Task A_small_object_is_created_once_in_one_request(int length)
    {
        using var client = new Fake();
        var data = RandomNumberGenerator.GetBytes(length);
        await new S3ContentBackend(client, "private-content").PutAsync(Name, new Source(data), Ct);
        Assert.Equal(["put"], client.Calls);
        Assert.Equal("*", client.Condition);
        Assert.Equal(data, client.Stored.ToArray());
    }

    [Theory]
    [InlineData(Part, new long[] { Part })]
    [InlineData(2 * Part, new long[] { Part, Part })]
    [InlineData(2 * Part + 4, new long[] { Part, Part, 4 })]
    public async Task A_large_object_goes_up_in_parts_and_appears_only_when_complete(int length, long[] parts)
    {
        using var client = new Fake();
        var data = RandomNumberGenerator.GetBytes(length);
        await new S3ContentBackend(client, "private-content").PutAsync(Name, new Source(data), Ct);
        Assert.Equal(parts, client.Parts);
        Assert.Equal("complete", client.Calls[^1]);
        Assert.Equal("*", client.Condition);
        Assert.Equal(data, client.Stored.ToArray());
    }

    [Fact]
    public async Task A_source_that_breaks_off_leaves_nothing_and_its_error_reaches_the_caller()
    {
        using var early = new Fake();
        await Assert.ThrowsAsync<InvalidDataException>(() => new S3ContentBackend(early, "private-content")
            .PutAsync(Name, new Source(new byte[Part], 1000), Ct));
        Assert.Empty(early.Calls);
        using var late = new Fake();
        await Assert.ThrowsAsync<InvalidDataException>(() => new S3ContentBackend(late, "private-content")
            .PutAsync(Name, new Source(new byte[3 * Part], Part + 1000), Ct));
        Assert.Equal(["begin", "part", "abort"], late.Calls);
    }

    [Theory]
    [InlineData("put", 10)]
    [InlineData("begin", Part)]
    [InlineData("part", Part)]
    [InlineData("complete", Part)]
    [InlineData("get", 0)]
    [InlineData("delete", 0)]
    public async Task A_failing_store_says_nothing_about_why(string call, int length)
    {
        using var client = new Fake { FailOn = call };
        var backend = new S3ContentBackend(client, "private-content");
        var error = await Assert.ThrowsAsync<ContentUnavailableException>(() => call switch
        {
            "get" => backend.OpenAsync(Name, 0, Ct),
            "delete" => backend.DeleteAsync(Name, Ct),
            _ => backend.PutAsync(name: Name, new Source(new byte[length]), Ct)
        });
        Assert.DoesNotContain("synthetic", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(call is "part" or "complete", client.Calls.Contains("abort"));
    }

    [Fact]
    public async Task A_timeout_is_an_unavailable_store_and_a_cancellation_stays_one()
    {
        using var slow = new Fake { FailOn = "part", Failure = new TaskCanceledException() };
        await Assert.ThrowsAsync<ContentUnavailableException>(() =>
            new S3ContentBackend(slow, "private-content").PutAsync(Name, new Source(new byte[Part]), Ct));
        Assert.Equal("abort", slow.Calls[^1]);
        using var cancel = new CancellationTokenSource();
        using var stopped = new Fake { FailOn = "part", Failure = new OperationCanceledException(), GivingUp = cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new S3ContentBackend(stopped, "private-content").PutAsync(Name, new Source(new byte[Part]), cancel.Token));
        Assert.Equal("abort", stopped.Calls[^1]);
    }

    [Fact]
    public async Task Reading_asks_for_the_rest_from_an_offset_and_only_a_missing_key_is_nothing()
    {
        using var client = new Fake();
        var backend = new S3ContentBackend(client, "private-content");
        await using (var whole = await backend.OpenAsync(Name, 0, Ct)) Assert.NotNull(whole);
        Assert.Null(client.Range);
        await using (var rest = await backend.OpenAsync(Name, 65552, Ct)) Assert.NotNull(rest);
        Assert.Contains("bytes=65552-", client.Range, StringComparison.Ordinal);
        client.FailOn = "get";
        client.Failure = Fake.Refusal(HttpStatusCode.NotFound, "NoSuchKey");
        Assert.Null(await backend.OpenAsync(Name, 0, Ct));
        client.Failure = Fake.Refusal(HttpStatusCode.NotFound, "NoSuchBucket");
        await Assert.ThrowsAsync<ContentUnavailableException>(() => backend.OpenAsync(Name, 0, Ct));
        client.Failure = Fake.Refusal(HttpStatusCode.RequestedRangeNotSatisfiable, "InvalidRange");
        await using var nothing = await backend.OpenAsync(Name, 10, Ct);
        Assert.Equal(-1, nothing!.ReadByte());
    }

    [Theory]
    [InlineData("http://storage.example.test", "private-content")]
    [InlineData("https://storage.example.test", "Private")]
    [InlineData("https://storage.example.test", "")]
    public void Only_https_and_a_bucket_name_are_taken(string url, string bucket)
    {
        using var client = new Fake(url);
        Assert.Throws<ArgumentException>(() => new S3ContentBackend(client, bucket));
    }

    private static IConfiguration Settings(string name, string? value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ContentStorage:Mode"] = "S3Compatible",
            ["ContentStorage:S3:Endpoint"] = "https://storage.example.test",
            ["ContentStorage:S3:Region"] = "eu-south-1",
            ["ContentStorage:S3:Bucket"] = "private-content",
            ["ContentStorage:S3:AccessKey"] = "synthetic-access",
            ["ContentStorage:S3:SecretKey"] = "synthetic-secret-key",
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(new byte[32])
        };
        settings[name] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Fact]
    public void The_s3_mode_needs_every_setting_and_an_https_name()
    {
        Assert.NotNull(ContentStorageConfiguration.Create(Settings("unused", null), true));
        Assert.NotNull(ContentStorageConfiguration.CreateDeleter(Settings("unused", null), true));
        foreach (var (name, value) in new (string, string?)[]
                 {
                     ("ContentStorage:S3:Endpoint", "http://storage.example.test"),
                     ("ContentStorage:S3:Endpoint", "https://127.0.0.1:9000"),
                     ("ContentStorage:S3:Endpoint", "https://localhost"),
                     ("ContentStorage:S3:Endpoint", "https://key:secret@storage.example.test"),
                     ("ContentStorage:S3:Endpoint", "https://storage.example.test/path"),
                     ("ContentStorage:S3:Region", null), ("ContentStorage:S3:Bucket", "No_Bucket"),
                     ("ContentStorage:S3:AccessKey", null), ("ContentStorage:S3:SecretKey", "short")
                 })
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                ContentStorageConfiguration.Create(Settings(name, value), true));
            Assert.DoesNotContain("synthetic", error.Message, StringComparison.Ordinal);
        }
    }
}
