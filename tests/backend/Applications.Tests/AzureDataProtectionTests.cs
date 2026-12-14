using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class AzureDataProtectionTests
{
    private static IConfiguration Config()=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["DataProtection:Mode"]="AzureBlobKeyVault",
        ["DataProtection:ApplicationName"]="rystem-synthetic",
        ["DataProtection:Azure:Account"]="syntheticaccount",
        ["DataProtection:Azure:Container"]="private-keys",
        ["DataProtection:Azure:VaultName"]="synthetic-vault",
        ["DataProtection:Azure:KeyName"]="wrapping-key",
        ["DataProtection:Azure:KeyVersion"]=new string('a',32),
        ["DataProtection:Azure:ManagedIdentityClientId"]="11111111-1111-4111-8111-111111111111"
    }).Build();

    [Fact]
    public void RegistersExplicitRepositoryAndEncryptorWithoutNetwork()
    {
        var config=Config();
        var settings=AzureDataProtection.Parse(config);
        Assert.Equal("https://syntheticaccount.blob.core.windows.net/private-keys/keys.xml",settings.Blob.AbsoluteUri);
        Assert.EndsWith("/keys/wrapping-key/"+new string('a',32),settings.Key.AbsoluteUri);
        var services=new ServiceCollection();
        services.AddLogging();
        Assert.Null(PersistentDataProtection.Configure(services,config));
        using var provider=services.BuildServiceProvider();
        var options=provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        Assert.NotNull(options.XmlRepository);
        Assert.NotNull(options.XmlEncryptor);
    }

    [Theory]
    [InlineData("Azure:Account","other.example.test")]
    [InlineData("Azure:Container","bad--name")]
    [InlineData("Azure:KeyVersion","latest")]
    [InlineData("Azure:ManagedIdentityClientId","00000000-0000-0000-0000-000000000000")]
    [InlineData("CertificatePassword","synthetic")]
    public void RejectsAmbiguousOrMixedModes(string key,string value)
    {
        var config=Config();
        config["DataProtection:"+key]=value;
        Assert.Throws<InvalidOperationException>(()=>AzureDataProtection.Parse(config));
    }

    [Fact]
    public void RefusesSharedArtifactContainer()
    {
        var config=Config();
        config["ArtifactStorage:Azure:Account"]="syntheticaccount";
        config["ArtifactStorage:Azure:Container"]="private-keys";
        Assert.Throws<InvalidOperationException>(()=>AzureDataProtection.Parse(config));
    }
}
