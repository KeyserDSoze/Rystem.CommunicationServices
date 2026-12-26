using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Marketplace;
using Rystem.CommunicationServices.Domains.Marketplace;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;
using Rystem.CommunicationServices.Infrastructures.Marketplace;

namespace Rystem.CommunicationServices.Applications.Marketplace;

/// <summary>Which parts of the marketplace a runtime profile serves (013). Off unless Marketplace:Enabled.</summary>
public sealed record MarketplaceRoles(bool Webhook, bool Workers, bool Portal)
{
    public static MarketplaceRoles Read(IConfiguration configuration) =>
        !configuration.GetValue<bool>(MarketplaceConfiguration.Enabled) ? new(false, false, false)
            : configuration["HostRuntime:Profile"] switch
            {
                null or "Combined" => new(true, true, true),
                "EmailApi" => new(true, false, false),
                "Dispatch" => new(false, true, false),
                "Administration" => new(false, false, true),
                _ => throw new InvalidOperationException("This runtime profile serves no part of the marketplace.")
            };
}

/// <summary>Reads and checks the settings. Each process needs only those of the parts it serves.</summary>
public static class MarketplaceConfiguration
{
    public const string Enabled = "Marketplace:Enabled", Connection = "PostgresMarketplace";

    public static IServiceCollection AddMarketplace(this IServiceCollection services)
    {
        services.AddSingleton(sp => Webhook(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp => new PostgresMarketplaceStore(DatabaseSources.Create(sp, Connection)));
        services.AddSingleton<IMarketplaceWebhookStore>(sp => sp.GetRequiredService<PostgresMarketplaceStore>());
        services.AddSingleton<MarketplaceWebhookService>();
        services.AddSingleton<IMarketplaceWorkStore>(sp => sp.GetRequiredService<PostgresMarketplaceStore>());
        services.AddSingleton<ILicensingHubClient>(sp =>
        {
            var (url, key) = Hub(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>().IsProduction());
            return new LicensingHubClient(url, key);
        });
        services.AddSingleton(sp => Meters(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<MarketplaceCycles>();
        services.TryAddSingleton(sp => new EntraBackchannel(OidcProviderClient.Handler(
            sp.GetRequiredService<IHostResolver>(), PrivateHosts(sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<IHostEnvironment>().IsProduction()))));
        services.AddSingleton<IEntraClient>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var production = sp.GetRequiredService<IHostEnvironment>().IsProduction();
            return new EntraClient(Entra(configuration, production), new OidcProviderClient(
                sp.GetRequiredService<EntraBackchannel>().Handler, sp.GetRequiredService<TimeProvider>(),
                PrivateHosts(configuration, production), allowLoopbackHttp: !production));
        });
        services.AddSingleton(sp => new EntraRedirect(new Uri(Address(sp.GetRequiredService<IConfiguration>(),
            "Marketplace:PortalUrl", sp.GetRequiredService<IHostEnvironment>().IsProduction()),
            EntraEndpoints.Prefix.TrimStart('/') + "/callback").AbsoluteUri));
        services.AddSingleton<IEntraAccountStore>(sp =>
            new PostgresEntraAccountStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<EntraSignInService>();
        services.AddSingleton<IMarketplaceViewStore>(sp => new PostgresMarketplaceViewStore(
            sp.GetRequiredService<TenantDatabase>(), sp.GetRequiredService<NpgsqlDataSource>(),
            sp.GetRequiredService<UsageMeters>()));
        services.AddHostedService<MarketplaceHostedService>();
        return services;
    }

    // Identity providers on private addresses that the operator names; a workstation's own outside production.
    private static IReadOnlyCollection<string> PrivateHosts(IConfiguration configuration, bool production)
    {
        var hosts = configuration.GetSection("Marketplace:Entra:AllowedPrivateHosts").Get<string[]>() ?? [];
        return production ? hosts : [.. hosts, "localhost", "127.0.0.1"];
    }

    /// <summary>The app registration. Microsoft's multi-tenant endpoints unless others are configured.</summary>
    public static EntraSettings Entra(IConfiguration configuration, bool production)
    {
        const string Microsoft = "https://login.microsoftonline.com/";
        var client = configuration["Marketplace:Entra:ClientId"];
        if (string.IsNullOrWhiteSpace(client) || client.Length > 200 || production && !Guid.TryParse(client, out _))
            throw new InvalidOperationException("Marketplace:Entra:ClientId is the application ID of the app registration.");
        var secret = configuration["Marketplace:Entra:ClientSecret"] is { Length: > 0 }
            ? Secret(configuration, "Marketplace:Entra:ClientSecret", 8) : null;
        if (production && secret is null)
            throw new InvalidOperationException("Marketplace:Entra:ClientSecret is the secret of the app registration.");
        string Endpoint(string key, string fallback)
        {
            var value = configuration[key] is { Length: > 0 } configured ? configured : fallback;
            _ = Address(value.Replace("{tenantid}", Guid.Empty.ToString("D"), StringComparison.Ordinal), key, production);
            return value;
        }
        var issuer = Endpoint("Marketplace:Entra:Issuer", Microsoft + "{tenantid}/v2.0");
        // One issuer for every tenant would let any directory's administrator speak for another.
        if (production && !issuer.Contains("{tenantid}", StringComparison.Ordinal))
            throw new InvalidOperationException("Marketplace:Entra:Issuer names the tenant with {tenantid}.");
        return new(client, secret,
            Endpoint("Marketplace:Entra:AuthorizationEndpoint", Microsoft + "organizations/oauth2/v2.0/authorize"),
            Endpoint("Marketplace:Entra:TokenEndpoint", Microsoft + "organizations/oauth2/v2.0/token"), issuer);
    }

    public static WebhookSettings Webhook(IConfiguration configuration)
    {
        var header = configuration["Marketplace:WebhookKeyHeader"] is { Length: > 0 } named ? named : "X-API-Key";
        if (header.Length > 100 || !header.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new InvalidOperationException("Marketplace:WebhookKeyHeader is a header name.");
        return new(header, Secret(configuration, "Marketplace:WebhookKey", 32),
            Secret(configuration, "Marketplace:SigningSecret", 32));
    }

    /// <summary>The consumption tag of each meter: Marketplace:Tags:{meter}, sent e-mail as "email_sent" by default.</summary>
    public static UsageMeters Meters(IConfiguration configuration)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal) { [UsageMeter.Email] = UsageMeter.EmailTag };
        foreach (var setting in configuration.GetSection("Marketplace:Tags").GetChildren())
            tags[setting.Key.ToLowerInvariant()] = setting.Value is { } tag && UsageMeter.IsTag(tag) ? tag
                : throw new InvalidOperationException("Marketplace:Tags names a consumption tag of the hub for each meter.");
        return new(tags);
    }

    /// <summary>The hub's base address: HTTPS, or loopback HTTP outside production.</summary>
    public static (Uri Url, string ApiKey) Hub(IConfiguration configuration, bool production) =>
        (Address(configuration, "Marketplace:HubUrl", production), Secret(configuration, "Marketplace:HubApiKey", 16));

    public static Uri Address(IConfiguration configuration, string key, bool production) =>
        Address(configuration[key], key, production);

    private static Uri Address(string? value, string key, bool production) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.UserInfo.Length == 0 &&
        url.Query.Length == 0 && url.Fragment.Length == 0 && (url.Scheme == Uri.UriSchemeHttps ||
            !production && url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)
            ? url : throw new InvalidOperationException(key + " is an HTTPS address.");

    public static string Secret(IConfiguration configuration, string key, int minimum) =>
        configuration[key] is { } value && value.Length >= minimum && value.Length <= 512 &&
        value.All(c => c is > ' ' and <= '~')
            ? value : throw new InvalidOperationException($"{key} is a secret of {minimum} to 512 characters.");

    /// <summary>Stops the host at start when a setting of a part it serves is missing or weak (013-AC-02).</summary>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var roles = MarketplaceRoles.Read(configuration);
        var production = environment.IsProduction();
        if (roles.Webhook) _ = Webhook(configuration);
        if (roles.Workers) _ = Hub(configuration, production);
        if (roles.Workers || roles.Portal) _ = Meters(configuration);
        if (!roles.Portal) return;
        var portal = Address(configuration, "Marketplace:PortalUrl", production);
        if (portal.AbsolutePath != "/") throw new InvalidOperationException("Marketplace:PortalUrl is an origin.");
        _ = Entra(configuration, production);
    }
}
