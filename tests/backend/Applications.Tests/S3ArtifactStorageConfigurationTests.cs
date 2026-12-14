using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Storage;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class S3ArtifactStorageConfigurationTests
{
    private static IConfiguration Config()=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["ArtifactStorage:Mode"]="S3Compatible",
        ["ArtifactStorage:S3:Endpoint"]="https://storage.example.test:9000",
        ["ArtifactStorage:S3:Region"]="us-east-1",
        ["ArtifactStorage:S3:Bucket"]="opaque-artifacts",
        ["ArtifactStorage:S3:AccessKey"]="synthetic-access",
        ["ArtifactStorage:S3:SecretKey"]="synthetic-secret"
    }).Build();

    [Fact]
    public void ExplicitClientCompositionWithoutRequests()
    {
        var config=Config();
        var settings=S3ArtifactStorageConfiguration.Parse(config);
        Assert.Equal("https://storage.example.test:9000/",settings.Endpoint.AbsoluteUri);
        Assert.DoesNotContain("synthetic-secret",settings.ToString());
        using var store=Assert.IsType<S3ArtifactStore>(ArtifactStorageConfiguration.Create(config));
    }

    [Theory]
    [InlineData("Endpoint","http://storage.example.test")]
    [InlineData("Endpoint","https://user:pass@storage.example.test")]
    [InlineData("Endpoint","https://storage.example.test/prefix")]
    [InlineData("Endpoint","https://storage.example.test?token=x")]
    [InlineData("Bucket","../other")]
    [InlineData("Region","")]
    [InlineData("AccessKey","")]
    [InlineData("SecretKey","")]
    public void RejectsInvalidConfiguration(string key,string value)
    {
        var config=Config();
        config["ArtifactStorage:S3:"+key]=value;
        Assert.Throws<InvalidOperationException>(()=>S3ArtifactStorageConfiguration.Create(config));
    }
}
