using Amazon.Runtime;
using Amazon.S3;
using Rystem.CommunicationServices.Infrastructures.Storage;
using System.Net;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Storage;

/// <summary>Explicit operator-controlled private S3 endpoint. No ambient credential chain.</summary>
public static class S3ArtifactStorageConfiguration
{
    public sealed record Settings(Uri Endpoint,string Region,string Bucket,string AccessKey,string SecretKey)
    {
        public override string ToString()=>"S3 configuration [redacted]";
    }

    private static bool Valid(string? value,string pattern)=>value is not null &&
        Regex.IsMatch(value,pattern,RegexOptions.CultureInvariant);

    public static Settings Parse(IConfiguration config)
    {
        var endpoint=config["ArtifactStorage:S3:Endpoint"];
        var region=config["ArtifactStorage:S3:Region"];
        var bucket=config["ArtifactStorage:S3:Bucket"];
        var access=config["ArtifactStorage:S3:AccessKey"];
        var secret=config["ArtifactStorage:S3:SecretKey"];
        if(endpoint is not {Length:>0 and <=512} || endpoint.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(endpoint,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps ||
            uri.HostNameType!=UriHostNameType.Dns || uri.IsLoopback || uri.UserInfo.Length!=0 ||
            uri.AbsolutePath!="/" || uri.Query.Length!=0 || uri.Fragment.Length!=0 ||
            !Valid(region,@"\A[a-z0-9][a-z0-9-]{0,62}\z") ||
            !Valid(bucket,@"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z") || IPAddress.TryParse(bucket,out _) ||
            !Valid(access,@"\A[!-~]{3,128}\z") ||
            !Valid(secret,@"\A[!-~]{8,256}\z"))
            throw new InvalidOperationException("Explicit private S3 storage configuration required.");
        return new(uri,region!,bucket!,access!,secret!);
    }

    public static S3ArtifactStore Create(IConfiguration config)
    {
        var settings=Parse(config);
        AmazonS3Client? client=null;
        try
        {
            client=new AmazonS3Client(new BasicAWSCredentials(settings.AccessKey,settings.SecretKey),
                new AmazonS3Config
                {
                    ServiceURL=settings.Endpoint.AbsoluteUri,
                    AuthenticationRegion=settings.Region,
                    ForcePathStyle=true,
                    UseHttp=false,
                    MaxErrorRetry=0,
                    Timeout=TimeSpan.FromSeconds(30)
                });
            return new S3ArtifactStore(client,settings.Bucket,ownsClient:true);
        }
        catch(Exception)
        {
            client?.Dispose();
            throw new InvalidOperationException("S3 artifact client configuration refused.");
        }
    }
}
