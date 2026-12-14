using Rystem.CommunicationServices.Domains.Email;
using System.Net;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;

var verifyRestoredDatabase = args.Length == 1 && args[0] == "--verify-restored-database";
if (!verifyRestoredDatabase && args.Contains("--verify-restored-database",StringComparer.Ordinal))
{
    Console.Error.WriteLine("Restored database verification requires exactly one argument.");
    Environment.ExitCode=1;
    return;
}
var builder = WebApplication.CreateBuilder(verifyRestoredDatabase ? Array.Empty<string>() : args);
if (verifyRestoredDatabase) builder.Logging.ClearProviders();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<WorkerTelemetry>();
builder.Services.AddHostedService<AggregateMetricsExporter>();
// Register lazy factories independently of late host configuration. The
// capability connections are resolved only when the final opt-in is enabled.
builder.Services.AddPublicEmailApi();
builder.Services.AddSingleton(sp => new AdminHttpOptions(
    sp.GetRequiredService<IConfiguration>().GetValue<bool>("Administration:AllowDevelopmentDefaults")));
builder.Services.AddSingleton(sp =>
{
    var connection = sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres");
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
    return NpgsqlDataSource.Create(connection);
});
builder.Services.AddSingleton(sp => new TenantDatabase(sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresTenant")));
builder.Services.AddSingleton<PostgresAdministratorStore>();
builder.Services.AddSingleton<IAdministratorStore>(sp => sp.GetRequiredService<PostgresAdministratorStore>());
builder.Services.AddSingleton<IAdministratorPasswordHasher, IdentityPasswordHasher>();
builder.Services.AddSingleton<IAdminSessionStore, PostgresAdminSessionStore>();
builder.Services.AddSingleton<AdministratorService>();
builder.Services.AddSingleton<AdminSessionService>();
builder.Services.AddSingleton<IOrganizationStore, PostgresOrganizationStore>();
builder.Services.AddSingleton<OrganizationService>();
builder.Services.AddSingleton<IMembershipStore, PostgresMembershipStore>();
builder.Services.AddSingleton<MembershipService>();
builder.Services.AddSingleton<IOrganizationAdministrationStore, PostgresOrganizationAdministrationStore>();
builder.Services.AddSingleton<OrganizationAdministrationService>();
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
builder.Services.AddSingleton<IApiKeyStore, PostgresApiKeyStore>();
builder.Services.AddSingleton<IRecipientSuppressionStore, PostgresRecipientSuppressionStore>();
builder.Services.AddSingleton<IDkimKeyStore, PostgresDkimKeyStore>();
builder.Services.AddSingleton<IDkimKeyGenerator>(sp =>
    Rystem.CommunicationServices.Applications.Email.DkimConfiguration.Create(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<DkimKeyService>();
builder.Services.AddSingleton(sp => new PostgresDnsRefreshStore(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresDnsWorker")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgresDnsWorker is required for periodic DNS refresh.")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.DnsRefreshHostedService>();
builder.Services.AddSingleton(sp => new PostgresOutboxRetentionStore(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresOutboxRetention")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgresOutboxRetention is required for periodic outbox retention.")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.OutboxRetentionHostedService>();
builder.Services.AddSingleton(sp => new PostgresOutboxWorkerStore(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresOutboxWorker")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgresOutboxWorker is required for dispatch.")));
builder.Services.AddSingleton(sp => new PostgresDkimSigningStore(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresDkimSigning")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgresDkimSigning is required for dispatch.")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.OutboxDispatchHostedService>();
builder.Services.AddSingleton(sp => new PostgresFeedbackCorrelationStore(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresFeedbackCorrelation")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgresFeedbackCorrelation is required for DSN intake.")));
builder.Services.AddSingleton(sp => new PostgresRecipientBounceStore(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("PostgresRecipientBounce")
    ?? throw new InvalidOperationException("ConnectionStrings:PostgresRecipientBounce is required for DSN intake.")));
builder.Services.AddHostedService<Rystem.CommunicationServices.Applications.Email.DsnIntakeHostedService>();
builder.Services.AddAuthentication(AdminAuthentication.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, AdminAuthentication>(AdminAuthentication.SchemeName, _ => { });
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AdminEndpoints.ReadyPolicy, policy =>
        policy.RequireAuthenticatedUser().RequireClaim(AdminAuthentication.ChangedClaim, "true"));
    options.AddPolicy(AdminEndpoints.PlatformPolicy, policy =>
        policy.RequireAuthenticatedUser().RequireClaim(AdminAuthentication.ChangedClaim, "true")
            .RequireClaim(AdminAuthentication.PlatformClaim, "true"));
});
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

var app = builder.Build();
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

var enabled = app.Configuration.GetValue("Administration:Enabled", true);
var publicEmailEnabled = app.Configuration.GetValue<bool>("EmailPublicApi:Enabled");
if (publicEmailEnabled && !enabled)
    throw new InvalidOperationException("Public email API requires initialized administration and tenant security.");
var developmentDefaults = app.Services.GetRequiredService<AdminHttpOptions>().Development;
app.MapHealthChecks("/api/health");
app.MapGet("/api/ready",ApplicationReadiness.CheckAsync).AllowAnonymous();
if (enabled)
{
    _ = app.Services.GetRequiredService<DomainAdmissionPolicy>();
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

    if (publicEmailEnabled)
        await app.Services.ValidatePublicEmailApiAsync();

    if (app.Configuration.GetValue<bool>("EmailDkim:Enabled"))
        _ = app.Services.GetRequiredService<IDkimKeyGenerator>();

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
    app.MapAdminEndpoints();
    if (publicEmailEnabled) app.MapPublicEmailEndpoints();
}
else
{
    // Explicitly prevent implicit authentication middleware from resolving the database in health-only mode.
    app.UseAuthentication();
}
app.Run();

public partial class Program { }
