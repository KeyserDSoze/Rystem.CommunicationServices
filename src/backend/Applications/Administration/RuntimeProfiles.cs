namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Explicit route/worker isolation; existing database guards are retained.</summary>
public enum RuntimeProfile { Combined, Administration, EmailApi, Dispatch, DnsRefresh, Retention, DnsProvisioning, HealthOnly, DatabaseCheck, KeyRingCheck, ProxyCheck, MailUser, Webhooks }

public static class RuntimeProfiles
{
    public static bool MapsAdministration(RuntimeProfile profile) =>
        profile is RuntimeProfile.Combined or RuntimeProfile.Administration;

    public static RuntimeProfile Read(IConfiguration config,bool production,bool offline=false)
    {
        var profile=config["HostRuntime:Profile"] switch
        {
            null or "Combined"=>RuntimeProfile.Combined,
            "Administration"=>RuntimeProfile.Administration,
            "EmailApi"=>RuntimeProfile.EmailApi,
            "Dispatch"=>RuntimeProfile.Dispatch,
            "DnsRefresh"=>RuntimeProfile.DnsRefresh,
            "Retention"=>RuntimeProfile.Retention,
            "DnsProvisioning"=>RuntimeProfile.DnsProvisioning,
            "HealthOnly"=>RuntimeProfile.HealthOnly,
            "DatabaseCheck"=>RuntimeProfile.DatabaseCheck,
            "KeyRingCheck"=>RuntimeProfile.KeyRingCheck,
            "ProxyCheck"=>RuntimeProfile.ProxyCheck,
            "MailUser"=>RuntimeProfile.MailUser,
            "Webhooks"=>RuntimeProfile.Webhooks,
            _=>throw new InvalidOperationException("Unsupported runtime profile.")
        };
        if(profile==RuntimeProfile.Combined) return profile;
        if(profile is RuntimeProfile.HealthOnly or RuntimeProfile.DatabaseCheck or RuntimeProfile.KeyRingCheck or RuntimeProfile.ProxyCheck)
        {
            ValidateHealthOnly(config,production,offline,profile==RuntimeProfile.KeyRingCheck);
            if(profile==RuntimeProfile.DatabaseCheck) DatabaseCheckConfiguration.Validate(config);
            if(profile==RuntimeProfile.KeyRingCheck) KeyRingCheckConfiguration.Validate(config);
            if(profile==RuntimeProfile.ProxyCheck) _=ProxyCheckConfiguration.Parse(config);
            return profile;
        }
        if(profile==RuntimeProfile.MailUser)
        {
            ValidateMailUser(config,production,offline);
            return profile;
        }
        RequireFlag(config,"MailUser:Enabled",false);
        if(!production || offline || !config.GetValue("Administration:Enabled",true) ||
            config.GetValue<bool>("Administration:InitializeOnly") ||
            config.GetValue<bool>("Administration:AllowDevelopmentDefaults") ||
            !string.IsNullOrEmpty(config["Administration:InitialPassword"]))
            throw new InvalidOperationException("Isolated runtime profiles require initialized production runtime security.");

        // The webhook, the workers and the sign-in of the marketplace belong to these three.
        if(profile is not (RuntimeProfile.Administration or RuntimeProfile.EmailApi or RuntimeProfile.Dispatch))
            RequireFlag(config,"Marketplace:Enabled",false);
        RequireFlag(config,"EmailPublicApi:Enabled",profile==RuntimeProfile.EmailApi);
        RequireFlag(config,"EmailOutbox:DispatchEnabled",profile==RuntimeProfile.Dispatch);
        RequireFlag(config,"EmailDns:RefreshEnabled",profile==RuntimeProfile.DnsRefresh);
        RequireFlag(config,"EmailOutbox:RetentionEnabled",profile==RuntimeProfile.Retention);
        RequireFlag(config,"EmailDsn:IntakeEnabled",false);
        RequireFlag(config,"MailEvents:WebhookDispatchEnabled",profile==RuntimeProfile.Webhooks);
        if(profile!=RuntimeProfile.Administration)
        {
            RequireFlag(config,"Mail:Enabled",false);
            RequireFlag(config,"Mail:MaintenanceEnabled",false);
            RequireFlag(config,"MailEvents:WebhooksEnabled",false);
        }
        // The administration may offer provisioning and apply it; the dedicated profile only applies it.
        if(profile!=RuntimeProfile.Administration)
            RequireFlag(config,"EmailDns:Provisioning:Enabled",profile==RuntimeProfile.DnsProvisioning);
        if(profile!=RuntimeProfile.DnsRefresh)
            RequireFlag(config,"EmailDns:RefreshDkim",false);
        if(profile!=RuntimeProfile.Administration)
        {
            RequireFlag(config,"EmailDkim:Enabled",profile==RuntimeProfile.Dispatch);
            if(config["DataProtection:Mode"] is not (null or "Default") ||
                config.GetValue<bool>("DataProtection:VerifyOnStartup"))
                throw new InvalidOperationException("Nonadministrative runtime must not use the administrative key ring.");
        }
        if(profile==RuntimeProfile.EmailApi && config["BackendTls:Mode"]!="ExplicitPfx")
            throw new InvalidOperationException("Isolated email API requires direct backend TLS.");
        return profile;
    }

    private static void ValidateHealthOnly(IConfiguration config,bool production,bool offline,bool keyRingCheck)
    {
        if(!production || offline || config.GetValue("Administration:Enabled",true) ||
            config.GetValue<bool>("Administration:InitializeOnly") ||
            config.GetValue<bool>("Administration:AllowDevelopmentDefaults") ||
            !string.IsNullOrEmpty(config["Administration:InitialPassword"]) ||
            (!keyRingCheck && config["DataProtection:Mode"] is not (null or "Default")) ||
            config["BackendTls:Mode"] is not (null or "Default") ||
            config["KeyVaultSecrets:Mode"] is not (null or "Disabled"))
            throw new InvalidOperationException("Health-only runtime requires disabled production service configuration.");

        foreach(var flag in new[]{
            "EmailPublicApi:Enabled","EmailOutbox:DispatchEnabled","EmailOutbox:RetentionEnabled",
            "EmailDns:RefreshEnabled","EmailDns:RefreshDkim","EmailDns:AllowTestDomains",
            "EmailDsn:IntakeEnabled","EmailDkim:Enabled","Telemetry:MetricsEnabled","EmailDns:Provisioning:Enabled",
            "DataProtection:VerifyOnStartup","Mail:Enabled","Mail:MaintenanceEnabled","MailUser:Enabled","Marketplace:Enabled",
            "MailEvents:WebhooksEnabled","MailEvents:WebhookDispatchEnabled"})
            RequireFlag(config,flag,false);
    }

    // Public where the administration is not: it serves the mail settings page and mail program discovery, over TLS
    // to its edge, with the mail user capability alone.
    private static void ValidateMailUser(IConfiguration config,bool production,bool offline)
    {
        if(!production || offline || config.GetValue("Administration:Enabled",true) ||
            config.GetValue<bool>("Administration:InitializeOnly") ||
            config.GetValue<bool>("Administration:AllowDevelopmentDefaults") ||
            !string.IsNullOrEmpty(config["Administration:InitialPassword"]) ||
            config["DataProtection:Mode"] is not (null or "Default") ||
            config["KeyVaultSecrets:Mode"] is not (null or "Disabled") ||
            config["BackendTls:Mode"]!="ExplicitPfx")
            throw new InvalidOperationException("The mail user profile runs without administration, behind TLS.");
        // Its edge names the visitor: without that, every visitor is one, and one can use up everybody's attempts.
        if(string.IsNullOrEmpty(config["MailUser:TrustedProxyAddress"]))
            throw new InvalidOperationException("The mail user profile requires MailUser:TrustedProxyAddress.");
        RequireFlag(config,"MailUser:Enabled",true);
        foreach(var flag in new[]{
            "EmailPublicApi:Enabled","EmailOutbox:DispatchEnabled","EmailOutbox:RetentionEnabled",
            "EmailDns:RefreshEnabled","EmailDns:RefreshDkim","EmailDns:AllowTestDomains",
            "EmailDsn:IntakeEnabled","EmailDkim:Enabled","EmailDns:Provisioning:Enabled",
            "DataProtection:VerifyOnStartup","Mail:Enabled","Mail:MaintenanceEnabled","Marketplace:Enabled",
            "MailEvents:WebhooksEnabled","MailEvents:WebhookDispatchEnabled"})
            RequireFlag(config,flag,false);
    }

    private static void RequireFlag(IConfiguration config,string key,bool expected)
    {
        if(config.GetValue<bool>(key)!=expected)
            throw new InvalidOperationException("Runtime profile has conflicting feature flags.");
    }
}
