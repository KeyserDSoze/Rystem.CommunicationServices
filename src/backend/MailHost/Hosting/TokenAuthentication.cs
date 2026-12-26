using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>Sign-in of mail programs with app passwords and with the tokens of organizations' identity providers,
/// which are reached only as <see cref="OidcProviderClient"/> allows.</summary>
public static class TokenAuthentication
{
    public static IServiceCollection AddTokenAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var allowed = configuration.GetSection("MailIdentity:AllowedPrivateHosts").Get<string[]>() ?? [];
        services.AddSingleton<ITenantTokenValidator>(x => OidcProviderClient.Create(
            x.GetService<IHostResolver>() ?? new SystemHostResolver(), allowed, x.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IMailAuthenticator>(x => new MailAuthenticationService(x.GetRequiredService<PostgresMailCredentialStore>(),
            x.GetRequiredService<ITenantTokenValidator>(), x.GetService<TimeProvider>() ?? TimeProvider.System));
        return services;
    }
}
