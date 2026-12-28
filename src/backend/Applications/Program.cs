using Rystem.CommunicationServices.Applications.Marketplace;
using Rystem.CommunicationServices.Infrastructures.Marketplace;
using Rystem.CommunicationServices.Applications.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Email;
using System.Net;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;
using Rystem.CommunicationServices.Applications.Storage;
using Rystem.CommunicationServices.Applications.Security;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Rystem.CommunicationServices.Infrastructures.Filtering;
using Microsoft.Extensions.DependencyInjection.Extensions;

var verifyRestoredDatabase = args.Length == 1 && args[0] == "--verify-restored-database";
if (!verifyRestoredDatabase && args.Contains("--verify-restored-database",StringComparer.Ordinal))
{
    Console.Error.WriteLine("Restored database verification requires exactly one argument.");
    Environment.ExitCode=1;
    return;
}
var resetAdministrator = args.Length == 1 && args[0] == AdministratorRecoveryCommand.Argument;
if (!resetAdministrator && args.Contains(AdministratorRecoveryCommand.Argument,StringComparer.Ordinal))
{
    Console.Error.WriteLine("Administrator recovery requires exactly one argument.");
    Environment.ExitCode=1;
    return;
}
// One-off commands read configuration only, stay quiet and open no listener.
var offlineCommand = verifyRestoredDatabase || resetAdministrator;
var builder = WebApplication.CreateBuilder(offlineCommand ? Array.Empty<string>() : args);
if (offlineCommand) builder.Logging.ClearProviders();
// The path of an unsubscribe link is its credential: request lines are not written, as at the edge.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
var runtimeProfile=RuntimeProfiles.Read(builder.Configuration,builder.Environment.IsProduction(),
    offlineCommand || builder.Configuration.GetValue<bool>("Administration:InitializeOnly"));
// Minimal acceptance hosts register no mail, secret, artifact, auth or telemetry services.
// DatabaseCheck registers guarded pools; KeyRingCheck registers a dedicated synthetic ring.
if(runtimeProfile is RuntimeProfile.HealthOnly or RuntimeProfile.DatabaseCheck or RuntimeProfile.KeyRingCheck or RuntimeProfile.ProxyCheck)
{
    builder.Services.AddHealthChecks();
    var databaseCheck=runtimeProfile==RuntimeProfile.DatabaseCheck;
    var keyRingCheck=runtimeProfile==RuntimeProfile.KeyRingCheck;
    if(keyRingCheck) AzureDataProtection.Configure(builder.Services,builder.Configuration);
    if(databaseCheck)
    {
        builder.Services.AddSingleton(sp=>DatabaseSources.Create(sp,"Postgres"));
        builder.Services.AddSingleton(sp=>DatabaseSources.CreateTenant(sp));
    }
    await using var healthApp=builder.Build();
    if(RuntimeProfiles.Read(healthApp.Configuration,healthApp.Environment.IsProduction())!=runtimeProfile)
        throw new InvalidOperationException("Runtime profile changed during host construction.");
    if(databaseCheck)
    {
        try
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await RuntimeDatabaseGuard.ValidateAsync(
                healthApp.Services.GetRequiredService<NpgsqlDataSource>(),
                healthApp.Services.GetRequiredService<TenantDatabase>(),deadline.Token);
        }
        catch(Exception)
        {
            throw new InvalidOperationException("Database acceptance startup validation failed.");
        }
        healthApp.MapGet("/api/ready",ApplicationReadiness.CheckDatabaseAsync);
    }
    else if(keyRingCheck)
    {
        // A startup-only synthetic roundtrip may initialize the dedicated ring.
        // Never repeat it per request or claim that the ring remains reachable.
        KeyRingStartupVerification.Verify(healthApp.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>());
        healthApp.MapGet("/api/ready",(HttpContext http)=>
        {
            http.Response.Headers.CacheControl="no-store";
            return Results.Ok(new {ready=true,keyRingStartupVerified=true});
        });
    }
    else if(runtimeProfile==RuntimeProfile.ProxyCheck)
    {
        var proxy=ProxyCheckConfiguration.Parse(healthApp.Configuration);
        healthApp.MapGet("/api/ready",(HttpContext http)=>proxy.Check(http));
    }
    else
    {
        healthApp.MapGet("/api/ready",(HttpContext http)=>
        {
            http.Response.Headers.CacheControl="no-store";
            return Results.Json(new {ready=false},statusCode:StatusCodes.Status503ServiceUnavailable);
        });
    }
    healthApp.MapHealthChecks("/api/health");
    await healthApp.RunAsync();
    return;
}

// The publicly reachable mail settings page: no administration, no other capability than its own.
if(runtimeProfile==RuntimeProfile.MailUser)
{
    using var userBackendCertificate=PrivateBackendTls.Configure(builder);
    builder.Services.AddHealthChecks();
    builder.Services.AddMailClientHosts().AddMailIdentity().AddMailUser();
    builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024);
    await using var userApp=builder.Build();
    if(RuntimeProfiles.Read(userApp.Configuration,userApp.Environment.IsProduction())!=runtimeProfile)
        throw new InvalidOperationException("Runtime profile changed during host construction.");
    using(var startup=new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        await userApp.Services.ValidateMailUserAsync(startup.Token);
    userApp.MapHealthChecks("/api/health");
    userApp.MapGet("/api/ready",ApplicationReadiness.CheckMailUserAsync);
    userApp.MapMailUserEndpoints();
    await userApp.RunAsync();
    return;
}

// Only the serving host may load explicit version-pinned runtime secrets.
if(!offlineCommand && !builder.Configuration.GetValue<bool>("Administration:InitializeOnly") &&
    builder.Configuration.GetValue("Administration:Enabled",true))
{
    using var secretDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
    try { await VersionedKeyVaultSecrets.ApplyAsync(builder.Configuration,secretDeadline.Token); }
    catch(OperationCanceledException) when(secretDeadline.IsCancellationRequested)
    { throw new InvalidOperationException("Versioned Key Vault secret acquisition timed out."); }
}
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<WorkerTelemetry>();
builder.Services.AddHostedService<AggregateMetricsExporter>();
// Register lazy factories independently of late host configuration. The
// capability connections are resolved only when the final opt-in is enabled.
builder.Services.AddPublicEmailApi();
builder.Services.AddArtifactStorage();
builder.Services.AddSingleton(sp => new AdminHttpOptions(
    sp.GetRequiredService<IConfiguration>().GetValue<bool>("Administration:AllowDevelopmentDefaults")));
builder.Services.AddSingleton(sp => DatabaseSources.Create(sp,"Postgres"));
builder.Services.AddSingleton(sp => DatabaseSources.CreateTenant(sp));
builder.Services.AddSingleton<PostgresAdministratorStore>();
builder.Services.AddSingleton<IAdministratorStore>(sp => sp.GetRequiredService<PostgresAdministratorStore>());
builder.Services.AddSingleton<IAdministratorPasswordHasher, IdentityPasswordHasher>();
builder.Services.AddSingleton<IAdminSessionStore, PostgresAdminSessionStore>();
builder.Services.AddSingleton<AdminClientAddress>();
builder.Services.AddSingleton<IMfaStore, PostgresMfaStore>();
builder.Services.AddSingleton<IMfaSecretProtector, DataProtectionMfaSecretProtector>();
builder.Services.AddSingleton(sp => new SecondFactorPolicy(
    sp.GetRequiredService<IConfiguration>().GetValue("Administration:RequireMfa", true)));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MfaService>();
builder.Services.AddSingleton<AdministratorService>();
builder.Services.AddSingleton<AdminSessionService>();
builder.Services.AddSingleton<IOrganizationStore, PostgresOrganizationStore>();
builder.Services.AddSingleton<OrganizationService>();
builder.Services.AddSingleton<IMembershipStore, PostgresMembershipStore>();
builder.Services.AddSingleton<MembershipService>();
builder.Services.AddSingleton<IOrganizationAdministrationStore, PostgresOrganizationAdministrationStore>();
builder.Services.AddSingleton<OrganizationAdministrationService>();
builder.Services.AddSingleton<IServiceAreaStore, PostgresServiceAreaStore>();
builder.Services.AddSingleton<ServiceAreaService>();
builder.Services.AddSingleton<IOrganizationLifecycleStore, PostgresOrganizationLifecycleStore>();
builder.Services.AddSingleton<OrganizationLifecycleService>();
builder.Services.AddSingleton<IDomainDns>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IHostEnvironment>();
    return Rystem.CommunicationServices.Applications.Email.DnsResolverConfiguration.Create(
        config["EmailDns:ResolverAddress"],
        config.GetValue("EmailDns:ResolverPort", 53),
        config.GetValue<bool>("EmailDns:RequireAuthenticatedData"),
        environment.IsDevelopment() || environment.IsEnvironment("Testing"));
});
// The record checks use the same resolver settings through their own port.
builder.Services.AddSingleton<IDnsLookup>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IHostEnvironment>();
    return Rystem.CommunicationServices.Applications.Email.DnsResolverConfiguration.Create(
        config["EmailDns:ResolverAddress"],
        config.GetValue("EmailDns:ResolverPort", 53),
        config.GetValue<bool>("EmailDns:RequireAuthenticatedData"),
        environment.IsDevelopment() || environment.IsEnvironment("Testing"));
});
builder.Services.AddSingleton(sp => DnsProvisioningConfiguration.Create(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<IDomainDnsStore, PostgresDomainDnsStore>();
builder.Services.AddMail();
builder.Services.AddMailUser();
builder.Services.AddMarketplace();
builder.Services.AddWebhooks();
builder.Services.AddSingleton<DnsRecordsService>();
builder.Services.AddSingleton(sp => DnsProvisioningConfiguration.Provisioning(sp.GetRequiredService<IConfiguration>()));
// Null without a configured key: service principal secrets are then neither saved nor used.
builder.Services.AddSingleton<IDnsCredentialProtector>(sp =>
    DnsProvisioningConfiguration.CreateProtector(sp.GetRequiredService<IConfiguration>())!);
builder.Services.TryAddSingleton(sp => DnsProvisioningConfiguration.AzureHttp(sp.GetRequiredService<IConfiguration>()));
builder.Services.TryAddSingleton(new DnsProviderHttp(DnsProviderTransport.Shared));
builder.Services.AddSingleton<IDnsZoneProviderFactory>(sp =>
{
    var http = sp.GetRequiredService<AzureDnsHttp>();
    var azure = new AzureDnsZoneProviderFactory(http,
        sp.GetRequiredService<IConfiguration>()[DnsProvisioningConfiguration.ManagedIdentityClientId],
        DnsProvisioningConfiguration.Credentials(http),
        Rystem.CommunicationServices.Infrastructures.Cloud.AzureIdentity.Read(sp.GetRequiredService<IConfiguration>()));
    return new DnsZoneProviderFactory(azure, sp.GetRequiredService<DnsProviderHttp>());
});
builder.Services.AddSingleton<PostgresDnsZoneGrantStore>();
builder.Services.AddSingleton<IDnsZoneGrants>(sp => sp.GetRequiredService<PostgresDnsZoneGrantStore>());
builder.Services.AddSingleton<IDnsZoneGrantStore>(sp => sp.GetRequiredService<PostgresDnsZoneGrantStore>());
builder.Services.AddSingleton<DnsZoneGrantService>();
builder.Services.AddSingleton<PostgresDnsOperationStore>();
builder.Services.AddSingleton<IDnsOperationStore>(sp => sp.GetRequiredService<PostgresDnsOperationStore>());
builder.Services.AddSingleton<IDnsDriftStore>(sp => sp.GetRequiredService<PostgresDnsOperationStore>());
builder.Services.AddSingleton<DnsPlanService>();
builder.Services.AddSingleton(sp => new PostgresDnsOperationQueue(DatabaseSources.Create(sp, DnsProvisioningHostedService.Connection)));
builder.Services.AddSingleton<IDnsOperationQueue>(sp => sp.GetRequiredService<PostgresDnsOperationQueue>());
builder.Services.AddSingleton(sp => new DnsOperationService(sp.GetRequiredService<IDnsOperationQueue>(),
    sp.GetRequiredService<IDnsZoneProviderFactory>(), sp.GetRequiredService<DnsProvisioningSettings>(),
    sp.GetRequiredService<DomainAdmissionPolicy>(), sp.GetService<IDnsCredentialProtector>()));
builder.Services.AddSingleton(sp => new DnsDriftService(sp.GetRequiredService<PostgresDnsOperationQueue>(),
    sp.GetRequiredService<IDnsZoneProviderFactory>(), sp.GetRequiredService<IDnsLookup>(),
    sp.GetRequiredService<DnsProvisioningSettings>(), sp.GetService<IDnsCredentialProtector>()));
builder.Services.AddHostedService<DnsProvisioningHostedService>();
builder.Services.AddSingleton(sp => new DnsZoneOpener(sp.GetRequiredService<IDnsZoneProviderFactory>(),
    sp.GetRequiredService<IDnsZoneGrants>(), sp.GetRequiredService<DnsProvisioningSettings>(),
    sp.GetService<IDnsCredentialProtector>()));
builder.Services.AddSingleton<IDnsConnectionStore, PostgresDnsConnectionStore>();
builder.Services.AddSingleton<DnsConnectionService>();
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IHostEnvironment>();
    var nonProduction = environment.IsDevelopment() || environment.IsEnvironment("Testing");
    var allowTestDomains = config.GetValue("EmailDns:AllowTestDomains", environment.IsEnvironment("Testing"));
    if (!nonProduction && allowTestDomains)
        throw new InvalidOperationException("Test DNS domains cannot be enabled in production.");
    var policy = new DomainAdmissionPolicy(nonProduction && allowTestDomains);
    policy.ValidateSnapshot();
    return policy;
});
builder.Services.AddSingleton<IDomainRegistrationStore, PostgresDomainRegistrationStore>();
builder.Services.AddSingleton<DomainRegistrationService>();
builder.Services.AddSingleton<ISenderStore, PostgresSenderStore>();
builder.Services.AddSingleton<ISenderGroupStore, PostgresSenderGroupStore>();
builder.Services.AddEmailTemplates();
builder.Services.AddEmailAttachments();
builder.Services.AddSingleton<IApiKeyStore, PostgresApiKeyStore>();
builder.Services.AddSingleton<IRecipientSuppressionStore, PostgresRecipientSuppressionStore>();
builder.Services.AddSingleton<ISendingAdministrationStore, PostgresSendingAdministrationStore>();
builder.Services.AddSingleton<SendingAdministrationService>();
builder.Services.AddSingleton<IUnsubscribeListStore, PostgresUnsubscribeListStore>();
builder.Services.AddSingleton<IUnsubscribeSettingsStore, PostgresUnsubscribeSettingsStore>();
builder.Services.AddSingleton<ISendReadinessStore, PostgresSendReadinessStore>();
builder.Services.AddSingleton(sp => ReadinessConfiguration.Create(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<SendReadinessService>();
builder.Services.AddSingleton<PostgresMessageQueryStore>();
builder.Services.AddSingleton<IMessageQueryStore>(sp => sp.GetRequiredService<PostgresMessageQueryStore>());
builder.Services.AddSingleton<IMailEventReader, PostgresMailEventReader>();
builder.Services.AddSingleton<IPortalTestSendStore>(sp => sp.GetRequiredService<PostgresMessageQueryStore>());
// Null without a configured filter: outgoing mail is then not judged.
builder.Services.AddSingleton(sp => ContentFilterConfiguration.Create(sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<RspamdContentFilter>>())!);
builder.Services.AddSingleton<PortalTestSendService>();
builder.Services.TryAddSingleton<IHostResolver, SystemHostResolver>();
// Null without a configured key: relay passwords are then neither saved nor used.
builder.Services.AddSingleton<ITransportCredentialProtector>(sp =>
    EmailDeliveryConfiguration.CreateProtector(sp.GetRequiredService<IConfiguration>())!);
builder.Services.AddSingleton(sp => EmailDeliveryConfiguration.Destinations(
    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>()));
builder.Services.AddSingleton<PostgresTransportConfigurationStore>();
builder.Services.AddSingleton<ITransportConfigurationStore>(sp => sp.GetRequiredService<PostgresTransportConfigurationStore>());
builder.Services.AddSingleton<ITransportSelector>(sp => sp.GetRequiredService<PostgresTransportConfigurationStore>());
builder.Services.AddSingleton<IPlatformDeliveryStore, PostgresPlatformDeliveryStore>();
builder.Services.AddSingleton<ISenderReadinessStore, PostgresSenderReadinessStore>();
builder.Services.AddSingleton<IDirectPlatformStore, PostgresDirectPlatformStore>();
builder.Services.AddSingleton<DirectPlatformService>();
builder.Services.AddSingleton<IFeedbackProviderStore, PostgresFeedbackProviderStore>();
builder.Services.AddSingleton<FeedbackProviderService>();
builder.Services.AddSingleton(sp => new SenderReadinessService(sp.GetRequiredService<IDnsLookup>(),
    sp.GetRequiredService<IConfiguration>().GetValue<bool>("EmailDns:RequireAuthenticatedData")));
builder.Services.AddSingleton<SafeSocketConnector>();
builder.Services.AddSingleton<IRelayProbe>(sp => new SmtpRelayProbe(sp.GetRequiredService<SafeSocketConnector>(),
    sp.GetService<SmtpAdditionalTrust>()));
builder.Services.AddSingleton(sp => new TransportConfigurationService(
    sp.GetRequiredService<ITransportConfigurationStore>(), sp.GetRequiredService<IPlatformDeliveryStore>(),
    sp.GetRequiredService<IHostResolver>(), sp.GetRequiredService<IRelayProbe>(),
    sp.GetRequiredService<RelayDestinationRules>(), sp.GetService<ITransportCredentialProtector>()));
builder.Services.AddSingleton<IDkimKeyStore, PostgresDkimKeyStore>();
builder.Services.AddSingleton<IDkimKeyGenerator>(sp =>
    Rystem.CommunicationServices.Applications.Email.DkimConfiguration.Create(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<DkimKeyService>();
builder.Services.AddSingleton(sp => new PostgresDnsRefreshStore(DatabaseSources.Create(sp,"PostgresDnsWorker")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.DnsRefreshHostedService>();
builder.Services.AddSingleton(sp => new PostgresOutboxRetentionStore(DatabaseSources.Create(sp,"PostgresOutboxRetention")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.OutboxRetentionHostedService>();
builder.Services.AddSingleton(sp => new PostgresDeliveryStore(DatabaseSources.Create(sp,"PostgresOutboxWorker")));
builder.Services.AddSingleton(sp => new PostgresDkimSigningStore(DatabaseSources.Create(sp,"PostgresDkimSigning")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.OutboxDispatchHostedService>();
builder.Services.AddOptions<HostOptions>().Configure<IConfiguration>((options,config)=>
{
    // The host must wait at least as long as the dispatcher may take to finish.
    if(config.GetValue<bool>("EmailOutbox:DispatchEnabled"))
        options.ShutdownTimeout=Rystem.CommunicationServices.Applications.Email.OutboxDispatchHostedService.DrainTimeout(config)+
            TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton(sp => new PostgresFeedbackCorrelationStore(DatabaseSources.Create(sp,"PostgresFeedbackCorrelation")));
builder.Services.AddSingleton(sp => new PostgresRecipientBounceStore(DatabaseSources.Create(sp,"PostgresRecipientBounce")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.DsnIntakeHostedService>();
builder.Services.AddAuthentication(AdminAuthentication.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, AdminAuthentication>(AdminAuthentication.SchemeName, _ => { });
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AdminEndpoints.EnrollmentPolicy, policy =>
        policy.RequireAuthenticatedUser().RequireClaim(AdminAuthentication.ChangedClaim, "true"));
    options.AddPolicy(AdminEndpoints.ReadyPolicy, policy =>
        policy.RequireAuthenticatedUser().RequireClaim(AdminAuthentication.ChangedClaim, "true")
            .RequireClaim(AdminAuthentication.SecondFactorClaim, "true"));
    options.AddPolicy(AdminEndpoints.PlatformPolicy, policy =>
        policy.RequireAuthenticatedUser().RequireClaim(AdminAuthentication.ChangedClaim, "true")
            .RequireClaim(AdminAuthentication.SecondFactorClaim, "true")
            .RequireClaim(AdminAuthentication.PlatformClaim, "true"));
});
// The top-level using keeps the independent wrapping certificate alive until host exit.
using var dataProtectionCertificate = offlineCommand || builder.Configuration.GetValue<bool>("Administration:InitializeOnly") ||
    !builder.Configuration.GetValue("Administration:Enabled",true) || !RuntimeProfiles.MapsAdministration(runtimeProfile) ? null :
    PersistentDataProtection.Configure(builder.Services,builder.Configuration);
builder.Services.AddAntiforgery();
builder.Services.AddOptions<AntiforgeryOptions>().Configure<AdminHttpOptions>((options, settings) =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = settings.Development ? "rystem-dev-csrf" : "__Host-rystem-csrf";
    options.Cookie.Path = "/";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = settings.Development ? CookieSecurePolicy.None : CookieSecurePolicy.Always;
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);

// Optional direct TLS is independent of the Data Protection wrapping certificate.
using var backendTlsCertificate = offlineCommand || builder.Configuration.GetValue<bool>("Administration:InitializeOnly")
    ? null : PrivateBackendTls.Configure(builder);

var app = builder.Build();
// Reject late profile changes, including attempts to bypass early listener/key-ring decisions.
if(RuntimeProfiles.Read(app.Configuration,app.Environment.IsProduction(),
    offlineCommand || app.Configuration.GetValue<bool>("Administration:InitializeOnly"))!=runtimeProfile)
    throw new InvalidOperationException("Runtime profile changed during host construction.");
_ = DnsProvisioningConfiguration.Simulator(app.Configuration);
if (verifyRestoredDatabase)
{
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var verified = await RestoredDatabaseVerification.ValidateAsync(app.Services,app.Configuration,deadline.Token);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            verified=true, schemaVersion=PostgresAdministratorStore.SchemaVersion, capabilityRoles=verified
        }));
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Restored database verification failed; review private configuration.");
        Environment.ExitCode=1;
    }
    finally { await app.DisposeAsync(); }
    return;
}
if (resetAdministrator)
{
    var recovered = false;
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        recovered = await AdministratorRecoveryCommand.RunAsync(app.Services,app.Configuration,deadline.Token);
    }
    catch (Exception) { }
    finally { await app.DisposeAsync(); }
    if (!recovered)
    {
        Console.Error.WriteLine("Administrator recovery failed; review private configuration.");
        Environment.ExitCode=1;
    }
    return;
}
if (app.Configuration.GetValue<bool>("Administration:InitializeOnly"))
{
    try
    {
        await app.Services.GetRequiredService<PostgresAdministratorStore>().MigrateAsync();
        await app.Services.GetRequiredService<AdministratorService>().BootstrapAsync(
            app.Configuration["Administration:InitialPassword"], false);
    }
    finally { await app.DisposeAsync(); }
    return;
}

// Pods share no disk unless given one. A key ring of a pod's own would sign people out on every other replica and
// make second factor secrets unreadable as soon as the pod is replaced.
if(app.Environment.IsProduction() && RuntimeProfiles.MapsAdministration(runtimeProfile) &&
    app.Configuration.GetValue("Administration:Enabled",true) &&
    !string.IsNullOrEmpty(app.Configuration["KUBERNETES_SERVICE_HOST"]) &&
    app.Configuration["DataProtection:Mode"] is null or "Default")
    throw new InvalidOperationException(
        "On Kubernetes every replica needs the same shared Data Protection key ring: set DataProtection:Mode.");
// This is an explicit serving-host gate, never used by offline initialization or restore verification.
if(RuntimeProfiles.MapsAdministration(runtimeProfile))
    KeyRingStartupVerification.VerifyIfEnabled(app.Services,app.Configuration);

var enabled = app.Configuration.GetValue("Administration:Enabled", true);
// A wrong content filter setting stops the process before anything listens.
_ = app.Services.GetService<OutgoingContentCheck>();
if (app.Configuration.GetValue<bool>(MailConfiguration.Enabled)) _ = app.Services.GetRequiredService<MailHostSettings>();
if (enabled && !app.Services.GetRequiredService<SecondFactorPolicy>().Required &&
    !app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
    throw new InvalidOperationException("Administration:RequireMfa can be false only in Development or Testing.");
var mailUserEnabled = app.Configuration.GetValue<bool>(MailUserConfiguration.Enabled);
if (mailUserEnabled && !enabled)
    throw new InvalidOperationException("The mail settings page runs with the administration or in the MailUser profile.");
var publicEmailEnabled = app.Configuration.GetValue<bool>("EmailPublicApi:Enabled");
if (publicEmailEnabled && !enabled)
    throw new InvalidOperationException("Public email API requires initialized administration and tenant security.");
var marketplace = MarketplaceRoles.Read(app.Configuration);
if (marketplace != new MarketplaceRoles(false, false, false) && !enabled)
    throw new InvalidOperationException("The marketplace requires initialized administration and tenant security.");
var developmentDefaults = app.Services.GetRequiredService<AdminHttpOptions>().Development;
app.MapHealthChecks("/api/health");
app.MapGet("/api/ready",ApplicationReadiness.CheckAsync).AllowAnonymous();
if(app.Configuration.GetValue<bool>(ScalingMetrics.Setting))
{
    // Each worker this process runs tells how much is waiting for it.
    var figures=new List<Func<CancellationToken,Task<(string Name,long Value)[]>>>();
    if(app.Configuration.GetValue<bool>("EmailOutbox:DispatchEnabled"))
        figures.Add(ScalingMetrics.Cached("rystem_delivery_backlog",
            ct=>app.Services.GetRequiredService<PostgresDeliveryStore>()
                .BacklogAsync(Rystem.CommunicationServices.Business.Mail.DeliveryService.RelayKinds,ct)));
    if(WebhookConfiguration.Dispatches(app.Configuration))
        figures.Add(ScalingMetrics.Cached("rystem_webhook_backlog",
            ct=>app.Services.GetRequiredService<PostgresWebhookDeliveryStore>().BacklogAsync(ct)));
    if(figures.Count>0) app.MapScalingMetrics(ScalingMetrics.Together(figures));
}
if (enabled)
{
    _ = app.Services.GetRequiredService<DomainAdmissionPolicy>();
    _ = app.Services.GetRequiredService<AdminClientAddress>();
    if (!string.IsNullOrEmpty(app.Configuration["Administration:Recovery:TemporaryPassword"]))
        throw new InvalidOperationException("Recovery settings belong to the offline recovery command only.");
    if (developmentDefaults && (!app.Environment.IsDevelopment() ||
        app.Configuration["urls"] != "http://127.0.0.1:8081" ||
        app.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any()))
        throw new InvalidOperationException("Development defaults require Development and explicit loopback URL http://127.0.0.1:8081.");

    if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
    {
        await app.Services.GetRequiredService<PostgresAdministratorStore>().MigrateAsync();
        await app.Services.GetRequiredService<TenantDatabase>().ValidateAsync();
        await app.Services.GetRequiredService<AdministratorService>().BootstrapAsync(
            app.Configuration["Administration:InitialPassword"], developmentDefaults);
    }
    else
    {
        if (!string.IsNullOrEmpty(app.Configuration["Administration:InitialPassword"]))
            throw new InvalidOperationException("Initial password belongs to offline initialization only.");
        // Validate resolver configuration before serving requests or starting periodic refresh.
        _ = app.Services.GetRequiredService<IDomainDns>();
        await RuntimeDatabaseGuard.ValidateAsync(app.Services.GetRequiredService<NpgsqlDataSource>(),
            app.Services.GetRequiredService<TenantDatabase>());
        if (await app.Services.GetRequiredService<IAdministratorStore>().FindBootstrapAsync() is null)
            throw new InvalidOperationException("Database not initialized. Run offline initialization.");
    }

    // Lost keys make every second factor unreadable, and only offline recovery brings the accounts back.
    if (app.Environment.IsProduction() && RuntimeProfiles.MapsAdministration(runtimeProfile) &&
        app.Configuration["DataProtection:Mode"] is null or "Default")
        app.Logger.LogWarning("Second factor secrets use the default Data Protection key ring. Keep it on persistent storage, " +
            "or set DataProtection:Mode; if it is lost, administrators need offline recovery.");

    // An unusable relay credential key or a lab setting in production stops the host here.
    _ = app.Services.GetService<ITransportCredentialProtector>();
    _ = app.Services.GetRequiredService<RelayDestinationRules>();
    _ = app.Services.GetRequiredService<DnsProvisioningSettings>();
    _ = app.Services.GetService<IDnsCredentialProtector>();
    // Lab webhook destinations in production, or administration without a usable secret key, stop the host here.
    _ = app.Services.GetRequiredService<WebhookDestinationOptions>();
    if (WebhookConfiguration.Administers(app.Configuration) && RuntimeProfiles.MapsAdministration(runtimeProfile))
        _ = app.Services.GetRequiredService<IWebhookSecretProtector>();

    // An unusable Portal:PublicApiBaseUrl stops the host here, not at the first request.
    if (RuntimeProfiles.MapsAdministration(runtimeProfile))
    {
        app.Services.GetRequiredService<SendReadinessSettings>();
        app.Services.GetRequiredService<DnsRecordsSettings>();
    }

    if (EmailTemplatesConfiguration.Enabled(app.Configuration) && RuntimeProfiles.MapsAdministration(runtimeProfile))
        await app.Services.GetRequiredService<PostgresTemplateStore>().ValidateAsync(CancellationToken.None);

    if (publicEmailEnabled)
        await app.Services.ValidatePublicEmailApiAsync();
    if (publicEmailEnabled && EmailAttachmentsConfiguration.Enabled(app.Configuration))
        await app.Services.ValidateEmailAttachmentsAsync();
    MarketplaceConfiguration.Validate(app.Configuration, app.Environment);
    // As the other restricted roles: development and tests may use one role for everything.
    if ((marketplace.Webhook || marketplace.Workers) && !app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
        await app.Services.GetRequiredService<PostgresMarketplaceStore>().ValidateAsync(CancellationToken.None);
    if (mailUserEnabled)
        await app.Services.ValidateMailUserAsync(CancellationToken.None);

    if (app.Configuration.GetValue<bool>("EmailDkim:Enabled"))
        _ = app.Services.GetRequiredService<IDkimKeyGenerator>();

    app.UseWhen(http => http.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase),
        admin => admin.UseStatusCodePages(context =>
            AdminError.WriteDefaultAsync(context.HttpContext.Response, context.HttpContext.RequestAborted)));
    app.Use(async (http, next) =>
    {
        if (http.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.Headers.CacheControl = "no-store";
            var loopback = http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip) &&
                http.Request.Host.Host == "127.0.0.1";
            if ((developmentDefaults && !loopback) || (!developmentDefaults && !http.Request.IsHttps))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }
        await next(http);
    });
    app.UseAuthentication();
    app.UseAuthorization();
    if(RuntimeProfiles.MapsAdministration(runtimeProfile)) app.MapAdminEndpoints();
    if(RuntimeProfiles.MapsAdministration(runtimeProfile)) app.MapEntraStatus(marketplace.Portal);
    if (marketplace.Portal)
    {
        app.MapEntraSignIn();
        app.MapMarketplaceViews();
    }
    if (publicEmailEnabled) app.MapPublicEmailEndpoints();
    if (mailUserEnabled) app.MapMailUserEndpoints();
    if (marketplace.Webhook) app.MapMarketplaceWebhook();
}
else
{
    // Explicitly prevent implicit authentication middleware from resolving the database in health-only mode.
    app.UseAuthentication();
}
app.Run();

public partial class Program { }
