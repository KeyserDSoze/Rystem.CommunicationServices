using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Security;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class VersionedKeyVaultSecretsTests
{
    private const string Prefix="KeyVaultSecrets:References:";
    private static IConfiguration Config()=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["KeyVaultSecrets:Mode"]="VersionPinned",
        ["KeyVaultSecrets:VaultName"]="synthetic-vault",
        ["KeyVaultSecrets:ManagedIdentityClientId"]="11111111-1111-4111-8111-111111111111",
        [Prefix+"DkimWrappingKey:Name"]="synthetic-dkim",
        [Prefix+"DkimWrappingKey:Version"]=new string('a',32),
        [Prefix+"SmtpPassword:Name"]="synthetic-smtp",
        [Prefix+"SmtpPassword:Version"]=new string('b',32)
    }).Build();

    [Fact]
    public async Task OnlyExplicitVersionedSlotsAreRead()
    {
        var config=Config();
        var settings=VersionedKeyVaultSecrets.Parse(config)!;
        Assert.Equal("https://synthetic-vault.vault.azure.net/",settings.Vault.AbsoluteUri);
        var calls=new List<string>();
        var values=await VersionedKeyVaultSecrets.ReadAllAsync(settings,(reference,ct)=>
        {
            calls.Add(reference.Name);
            Assert.Equal(32,reference.Version.Length);
            return Task.FromResult("synthetic-value");
        },default);
        Assert.Equal(2,calls.Count);
        Assert.Equal("synthetic-value",values["EmailDkim:WrappingKeyBase64"]);
        Assert.Equal("synthetic-value",values["EmailSmtp:Password"]);
        Assert.Null(config["EmailDkim:WrappingKeyBase64"]);
    }

    [Fact]
    public async Task TheDnsCredentialWrappingKeyHasItsOwnSlot()
    {
        var config=Config();
        config[Prefix+"DnsCredentialWrappingKey:Name"]="synthetic-dns";
        config[Prefix+"DnsCredentialWrappingKey:Version"]=new string('d',32);
        var values=await VersionedKeyVaultSecrets.ReadAllAsync(VersionedKeyVaultSecrets.Parse(config)!,
            (reference,ct)=>Task.FromResult(reference.Name),default);
        Assert.Equal("synthetic-dns",values["EmailDns:Provisioning:WrappingKeyBase64"]);
    }

    [Fact]
    public void RejectsDirectValueConflictAndArbitraryConfiguration()
    {
        var config=Config();
        config["EmailSmtp:Password"]="direct";
        Assert.Throws<InvalidOperationException>(()=>VersionedKeyVaultSecrets.Parse(config));
        config["EmailSmtp:Password"]=null;
        config[Prefix+"InitialPassword:Name"]="synthetic";
        config[Prefix+"InitialPassword:Version"]=new string('c',32);
        Assert.Throws<InvalidOperationException>(()=>VersionedKeyVaultSecrets.Parse(config));
    }

    [Fact]
    public async Task FailureIsRedactedAndNoPartialConfigurationIsReturned()
    {
        var config=Config();
        var settings=VersionedKeyVaultSecrets.Parse(config)!;
        var failure=await Assert.ThrowsAsync<InvalidOperationException>(()=>VersionedKeyVaultSecrets.ReadAllAsync(settings,
            (reference,ct)=>reference.Slot=="DkimWrappingKey"?Task.FromResult("synthetic-value"):
                Task.FromException<string>(new Exception("private-provider-detail")),default));
        Assert.DoesNotContain("private-provider-detail",failure.ToString());
        Assert.Null(config["EmailDkim:WrappingKeyBase64"]);
        Assert.Null(config["EmailSmtp:Password"]);
    }

    [Fact]
    public void DisabledModeDoesNotRequireCloudConfiguration()
    {
        Assert.Null(VersionedKeyVaultSecrets.Parse(new ConfigurationBuilder().AddInMemoryCollection().Build()));
        var config=Config();
        config[Prefix+"DkimWrappingKey:Version"]="latest";
        Assert.Throws<InvalidOperationException>(()=>VersionedKeyVaultSecrets.Parse(config));
    }
}
