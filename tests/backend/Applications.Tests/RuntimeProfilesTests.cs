using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class RuntimeProfilesTests
{
    private static IConfiguration Config(string? profile=null)
    {
        var values=new Dictionary<string,string?> { ["HostRuntime:Profile"]=profile };
        if(profile=="EmailApi")
        {
            values["EmailPublicApi:Enabled"]="true";
            values["BackendTls:Mode"]="ExplicitPfx";
        }
        if(profile=="Dispatch")
        {
            values["EmailOutbox:DispatchEnabled"]="true";
            values["EmailDkim:Enabled"]="true";
        }
        if(profile=="DnsRefresh") values["EmailDns:RefreshEnabled"]="true";
        if(profile=="Retention") values["EmailOutbox:RetentionEnabled"]="true";
        if(profile=="Webhooks") values["MailEvents:WebhookDispatchEnabled"]="true";
        if(profile=="DnsProvisioning") values["EmailDns:Provisioning:Enabled"]="true";
        if(profile=="MailUser")
        {
            values["Administration:Enabled"]="false";
            values["MailUser:Enabled"]="true";
            values["MailUser:TrustedProxyAddress"]="127.0.0.1";
            values["BackendTls:Mode"]="ExplicitPfx";
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData("Administration",true)]
    [InlineData("EmailApi",false)]
    [InlineData("Dispatch",false)]
    [InlineData("DnsRefresh",false)]
    [InlineData("Retention",false)]
    [InlineData("Webhooks",false)]
    [InlineData("MailUser",false)]
    public void IsolatedProfilesRequireExactFlags(string profile,bool admin)
    {
        var config=Config(profile);
        Assert.Equal(admin,RuntimeProfiles.MapsAdministration(RuntimeProfiles.Read(config,true)));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,false));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true,offline:true));
        config["EmailDsn:IntakeEnabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Theory]
    [InlineData("EmailApi")]
    [InlineData("Dispatch")]
    [InlineData("DnsRefresh")]
    [InlineData("Retention")]
    [InlineData("Webhooks")]
    public void DnsProvisioningBelongsToTheAdministrationAndItsWorker(string profile)
    {
        var config=Config(profile);
        config["EmailDns:Provisioning:Enabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void TheDnsProvisioningProfileServesNoAdministrationAndNeedsItsSwitch()
    {
        var config=Config("DnsProvisioning");
        Assert.Equal(RuntimeProfile.DnsProvisioning,RuntimeProfiles.Read(config,true));
        Assert.False(RuntimeProfiles.MapsAdministration(RuntimeProfile.DnsProvisioning));
        config["EmailDns:Provisioning:Enabled"]="false";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        foreach(var flag in new[]{"EmailPublicApi:Enabled","EmailOutbox:DispatchEnabled","EmailDns:RefreshEnabled","EmailDkim:Enabled"})
        {
            var other=Config("DnsProvisioning");
            other[flag]="true";
            Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(other,true));
        }
    }

    [Fact]
    public void AdministrationMayEnableDnsProvisioning()
    {
        var config=Config("Administration");
        config["EmailDns:Provisioning:Enabled"]="true";
        Assert.Equal(RuntimeProfile.Administration,RuntimeProfiles.Read(config,true));
        var health=Config("HealthOnly");
        health["Administration:Enabled"]="false";
        health["EmailDns:Provisioning:Enabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(health,true));
    }

    [Fact]
    public void NonadminRejectsKeyRingAndPlainHttpApi()
    {
        var config=Config("EmailApi");
        config["DataProtection:Mode"]="AzureBlobKeyVault";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        config["DataProtection:Mode"]=null;
        config["BackendTls:Mode"]="Default";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void ExistingCombinedBehaviorIsPreserved()
    {
        Assert.Equal(RuntimeProfile.Combined,RuntimeProfiles.Read(Config(),false,true));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(Config("unknown"),true));
    }
    [Fact]
    public void HealthOnlyRequiresExplicitDisabledAdministrationAndProduction()
    {
        var config=Config("HealthOnly");
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        config["Administration:Enabled"]="false";
        Assert.Equal(RuntimeProfile.HealthOnly,RuntimeProfiles.Read(config,true));
        Assert.False(RuntimeProfiles.MapsAdministration(RuntimeProfile.HealthOnly));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,false));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true,offline:true));
    }

    [Theory]
    [InlineData("Administration:InitializeOnly","true")]
    [InlineData("Administration:AllowDevelopmentDefaults","true")]
    [InlineData("Administration:InitialPassword","synthetic")]
    [InlineData("EmailPublicApi:Enabled","true")]
    [InlineData("EmailOutbox:DispatchEnabled","true")]
    [InlineData("EmailOutbox:RetentionEnabled","true")]
    [InlineData("EmailDns:RefreshEnabled","true")]
    [InlineData("EmailDns:RefreshDkim","true")]
    [InlineData("EmailDns:AllowTestDomains","true")]
    [InlineData("EmailDsn:IntakeEnabled","true")]
    [InlineData("EmailDkim:Enabled","true")]
    [InlineData("MailEvents:WebhooksEnabled","true")]
    [InlineData("MailEvents:WebhookDispatchEnabled","true")]
    [InlineData("Telemetry:MetricsEnabled","true")]
    [InlineData("DataProtection:VerifyOnStartup","true")]
    [InlineData("DataProtection:Mode","AzureBlobKeyVault")]
    [InlineData("BackendTls:Mode","ExplicitPfx")]
    [InlineData("KeyVaultSecrets:Mode","VersionPinned")]
    public void HealthOnlyRejectsConflictingConfiguration(string key,string value)
    {
        var config=Config("HealthOnly");
        config["Administration:Enabled"]="false";
        config[key]=value;
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Theory]
    [InlineData("EmailApi")]
    [InlineData("Dispatch")]
    [InlineData("DnsRefresh")]
    [InlineData("Retention")]
    [InlineData("DnsProvisioning")]
    [InlineData("Webhooks")]
    public void MailboxesBelongToTheAdministration(string profile)
    {
        foreach(var flag in new[]{"Mail:Enabled","Mail:MaintenanceEnabled"})
        {
            var config=Config(profile);
            config[flag]="true";
            Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        }
    }

    [Fact]
    public void AdministrationMayOfferMailboxesAndRunTheirMaintenance()
    {
        var config=Config("Administration");
        config["Mail:Enabled"]="true";
        config["Mail:MaintenanceEnabled"]="true";
        Assert.Equal(RuntimeProfile.Administration,RuntimeProfiles.Read(config,true));
        var health=Config("HealthOnly");
        health["Administration:Enabled"]="false";
        health["Mail:MaintenanceEnabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(health,true));
    }

    [Theory]
    [InlineData("Administration")]
    [InlineData("EmailApi")]
    [InlineData("Dispatch")]
    [InlineData("DnsRefresh")]
    [InlineData("Retention")]
    [InlineData("DnsProvisioning")]
    [InlineData("Webhooks")]
    [InlineData("HealthOnly")]
    public void TheMailSettingsPageBelongsToItsOwnProfile(string profile)
    {
        var config=Config(profile);
        if(profile=="HealthOnly") config["Administration:Enabled"]="false";
        config["MailUser:Enabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Theory]
    [InlineData("Administration:Enabled","true")]
    [InlineData("Administration:Enabled",null)]
    [InlineData("Administration:InitialPassword","synthetic")]
    [InlineData("Administration:AllowDevelopmentDefaults","true")]
    [InlineData("MailUser:Enabled","false")]
    [InlineData("Mail:Enabled","true")]
    [InlineData("Mail:MaintenanceEnabled","true")]
    [InlineData("EmailPublicApi:Enabled","true")]
    [InlineData("EmailDns:Provisioning:Enabled","true")]
    [InlineData("DataProtection:Mode","AzureBlobKeyVault")]
    [InlineData("KeyVaultSecrets:Mode","VersionPinned")]
    [InlineData("BackendTls:Mode","Default")]
    [InlineData("MailUser:TrustedProxyAddress",null)]
    [InlineData("MailEvents:WebhooksEnabled","true")]
    [InlineData("MailEvents:WebhookDispatchEnabled","true")]
    public void ThePublicPageProfileServesNothingElse(string key,string? value)
    {
        var config=Config("MailUser");
        Assert.Equal(RuntimeProfile.MailUser,RuntimeProfiles.Read(config,true));
        Assert.False(RuntimeProfiles.MapsAdministration(RuntimeProfile.MailUser));
        config[key]=value;
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    // The marketplace has a public route, workers and a sign-in: every other profile refuses its switch.
    [Theory]
    [InlineData("Administration",true)]
    [InlineData("EmailApi",true)]
    [InlineData("Dispatch",true)]
    [InlineData("DnsRefresh",false)]
    [InlineData("Retention",false)]
    [InlineData("DnsProvisioning",false)]
    [InlineData("Webhooks",false)]
    [InlineData("HealthOnly",false)]
    [InlineData("MailUser",false)]
    public void TheMarketplaceBelongsToThreeProfiles(string profile,bool served)
    {
        var config=Config(profile);
        if(profile=="HealthOnly") config["Administration:Enabled"]="false";
        config["Marketplace:Enabled"]="true";
        if(served) Assert.NotEqual(RuntimeProfile.Combined,RuntimeProfiles.Read(config,true));
        else Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void WebhooksAreSentByTheirOwnProfileAndAdministeredByTheAdministration()
    {
        var worker=Config("Webhooks");
        Assert.Equal(RuntimeProfile.Webhooks,RuntimeProfiles.Read(worker,true));
        worker["MailEvents:WebhookDispatchEnabled"]="false";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(worker,true));
        var administration=Config("Administration");
        administration["MailEvents:WebhooksEnabled"]="true";
        Assert.Equal(RuntimeProfile.Administration,RuntimeProfiles.Read(administration,true));
        foreach(var profile in new[]{"Administration","EmailApi","Dispatch","DnsRefresh","Retention","DnsProvisioning"})
        {
            var config=Config(profile);
            config["MailEvents:WebhookDispatchEnabled"]="true";
            Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        }
        foreach(var profile in new[]{"EmailApi","Dispatch","DnsRefresh","Retention","DnsProvisioning","Webhooks"})
        {
            var config=Config(profile);
            config["MailEvents:WebhooksEnabled"]="true";
            Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        }
    }
}
