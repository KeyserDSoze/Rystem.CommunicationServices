using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
var connection = builder.Configuration.GetConnectionString("Postgres");
var enabled = builder.Configuration.GetValue("Administration:Enabled", true);
var developmentDefaults = builder.Configuration.GetValue<bool>("Administration:AllowDevelopmentDefaults");
if (enabled)
{
    if (string.IsNullOrWhiteSpace(connection))
        throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
    if (developmentDefaults && (!builder.Environment.IsDevelopment() ||
        builder.Configuration["urls"] != "http://127.0.0.1:8081" ||
        builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any()))
        throw new InvalidOperationException("Development defaults require Development and explicit loopback URL http://127.0.0.1:8081.");

    builder.Services.AddSingleton(new AdminHttpOptions(developmentDefaults));
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
    builder.Services.AddSingleton<PostgresAdministratorStore>();
    builder.Services.AddSingleton<IAdministratorStore>(sp => sp.GetRequiredService<PostgresAdministratorStore>());
    builder.Services.AddSingleton<IAdministratorPasswordHasher, IdentityPasswordHasher>();
    builder.Services.AddSingleton<IAdminSessionStore, PostgresAdminSessionStore>();
    builder.Services.AddSingleton<AdministratorService>();
    builder.Services.AddSingleton<AdminSessionService>();
    builder.Services.AddAuthentication(AdminAuthentication.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, AdminAuthentication>(AdminAuthentication.SchemeName, _ => { });
    builder.Services.AddAuthorization(options => options.AddPolicy(AdminEndpoints.ReadyPolicy, policy =>
        policy.RequireAuthenticatedUser().RequireClaim(AdminAuthentication.ChangedClaim, "true")));
    builder.Services.AddAntiforgery(options =>
    {
        options.HeaderName = "X-CSRF-TOKEN";
        options.Cookie.Name = developmentDefaults ? "rystem-dev-csrf" : "__Host-rystem-csrf";
        options.Cookie.Path = "/";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = developmentDefaults ? CookieSecurePolicy.None : CookieSecurePolicy.Always;
    });
    builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);
}

var app = builder.Build();
app.MapHealthChecks("/api/health");
if (enabled)
{
    await app.Services.GetRequiredService<PostgresAdministratorStore>().MigrateAsync();
    await app.Services.GetRequiredService<AdministratorService>().BootstrapAsync(
        builder.Configuration["Administration:InitialPassword"], developmentDefaults);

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
app.Run();

public partial class Program { }
