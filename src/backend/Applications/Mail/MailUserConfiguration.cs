using System.Net;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>Where mail users reach their settings page, or null where there is none.</summary>
public sealed record MailUserSettings(Uri? PublicUrl)
{
    public const string CallbackPath = "/api/user/oidc/callback";
    public string? Origin => PublicUrl?.GetLeftPart(UriPartial.Authority);
    public string? RedirectUri => Origin is { } origin ? origin + CallbackPath : null;
}

/// <summary>Where a page request comes from: the direct peer, or what the page's own edge says.</summary>
public sealed class MailUserClientAddress(IConfiguration configuration)
{
    private readonly TrustedPublicProxy? proxy =
        (configuration[MailUserConfiguration.TrustedProxyAddress] ?? configuration["Administration:TrustedProxyAddress"])
            is { Length: > 0 } value ? new TrustedPublicProxy(value) : null;

    public bool TryResolve(HttpContext http, out IPAddress? client)
    {
        client = http.Connection.RemoteIpAddress;
        return proxy is null || proxy.TryResolve(http, out client);
    }
}

/// <summary>The mail settings page and mail program discovery are off unless MailUser:Enabled; identity providers
/// are reached by the administration and the page with the same guarded client.</summary>
public static class MailUserConfiguration
{
    public const string Enabled = "MailUser:Enabled", PublicUrl = "MailUser:PublicUrl",
        AllowedPrivateHosts = "MailIdentity:AllowedPrivateHosts", TrustedProxyAddress = "MailUser:TrustedProxyAddress";

    public static IServiceCollection AddMailIdentity(this IServiceCollection services)
    {
        services.TryAddSingleton<IHostResolver, SystemHostResolver>();
        services.TryAddSingleton(sp => OidcProviderClient.Create(sp.GetRequiredService<IHostResolver>(),
            sp.GetRequiredService<IConfiguration>().GetSection(AllowedPrivateHosts).Get<string[]>() ?? [],
            TimeProvider.System));
        services.AddSingleton<IIdentityProviderClient>(sp => sp.GetRequiredService<OidcProviderClient>());
        services.AddSingleton(sp =>
        {
            var configured = sp.GetRequiredService<IConfiguration>()[PublicUrl];
            if (string.IsNullOrEmpty(configured)) return new MailUserSettings((Uri?)null);
            if (!Uri.TryCreate(configured, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0)
                throw new InvalidOperationException("MailUser:PublicUrl is the HTTPS address of the mail settings page.");
            return new MailUserSettings(url);
        });
        return services;
    }

    /// <summary>The page's own capability: PostgresMailUser, which runs functions and reads no table.</summary>
    public static IServiceCollection AddMailUser(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            if (string.IsNullOrEmpty(configuration.GetConnectionString("PostgresMailUser")))
                throw new InvalidOperationException("ConnectionStrings:PostgresMailUser required.");
            return new PostgresMailUser(DatabaseSources.Create(sp, "PostgresMailUser"),
                ContentStorageConfiguration.Create(configuration, sp.GetRequiredService<IHostEnvironment>().IsProduction()),
                TimeProvider.System);
        });
        services.AddSingleton<IMailUserStore>(sp => sp.GetRequiredService<PostgresMailUser>());
        services.AddSingleton<MailUserSignInService>();
        services.AddSingleton<MailUserClientAddress>();
        return services;
    }

    public static async Task ValidateMailUserAsync(this IServiceProvider services, CancellationToken ct)
    {
        if (services.GetRequiredService<MailUserSettings>().PublicUrl is null)
            throw new InvalidOperationException("MailUser:PublicUrl required.");
        // Every new way into a mailbox is told in its Inbox, so the page needs the content store.
        var configuration = services.GetRequiredService<IConfiguration>();
        if (ContentStorageConfiguration.Create(configuration, services.GetRequiredService<IHostEnvironment>().IsProduction()) is null)
            throw new InvalidOperationException("The mail settings page requires content storage.");
        await services.GetRequiredService<PostgresMailUser>().ValidateAsync(ct);
        _ = services.GetRequiredService<MailUserSignInService>();
        _ = services.GetRequiredService<MailUserClientAddress>();
    }
}
