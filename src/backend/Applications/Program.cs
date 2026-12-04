using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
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
var enabled = app.Configuration.GetValue("Administration:Enabled", true);
var developmentDefaults = app.Services.GetRequiredService<AdminHttpOptions>().Development;
app.MapHealthChecks("/api/health");
if (enabled)
{
    if (developmentDefaults && (!app.Environment.IsDevelopment() ||
        app.Configuration["urls"] != "http://127.0.0.1:8081" ||
        app.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any()))
        throw new InvalidOperationException("Development defaults require Development and explicit loopback URL http://127.0.0.1:8081.");

    await app.Services.GetRequiredService<PostgresAdministratorStore>().MigrateAsync();
    await app.Services.GetRequiredService<TenantDatabase>().ValidateAsync();
    await app.Services.GetRequiredService<AdministratorService>().BootstrapAsync(
        app.Configuration["Administration:InitialPassword"], developmentDefaults);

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
}
else
{
    // Explicitly prevent implicit authentication middleware from resolving the database in health-only mode.
    app.UseAuthentication();
}
app.Run();

public partial class Program { }
