using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Storage;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class ArtifactStorageConfigurationTests
{
    private static IConfiguration Config()=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["ArtifactStorage:Mode"]="AzureManagedIdentity",
        ["ArtifactStorage:Azure:Account"]="syntheticaccount",
        ["ArtifactStorage:Azure:Container"]="private-artifacts",
        ["ArtifactStorage:Azure:ManagedIdentityClientId"]="11111111-1111-4111-8111-111111111111"
    }).Build();

    [Fact]
    public void ExplicitAzureCompositionDoesNotContactStorage()
    {
        var config=Config();
        var (uri,id)=ArtifactStorageConfiguration.ValidateAzure(config);
        Assert.Equal("https://syntheticaccount.blob.core.windows.net/private-artifacts",uri.AbsoluteUri);
        Assert.NotEqual(Guid.Empty,id);
        Assert.IsType<AzureBlobArtifactStore>(ArtifactStorageConfiguration.Create(config));
    }

    [Theory]
    [InlineData("Account","synthetic.example.test")]
    [InlineData("Container","bad--name")]
    [InlineData("Container","$root")]
    [InlineData("ManagedIdentityClientId","00000000-0000-0000-0000-000000000000")]
    public void RejectsAlternateEndpointsAndInvalidIdentity(string key,string value)
    {
        var config=Config();
        config["ArtifactStorage:Azure:"+key]=value;
        Assert.Throws<InvalidOperationException>(()=>ArtifactStorageConfiguration.Create(config));
    }

    [Fact]
    public void NoAmbientProviderOrImplicitFallback()
    {
        var config=Config();
        config["ArtifactStorage:Mode"]=null;
        Assert.Throws<InvalidOperationException>(()=>ArtifactStorageConfiguration.Create(config));
        config["ArtifactStorage:Mode"]="S3";
        Assert.Throws<InvalidOperationException>(()=>ArtifactStorageConfiguration.Create(config));
    }
}
