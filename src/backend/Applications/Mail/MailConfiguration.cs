using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>Mailboxes are off unless Mail:Enabled; maintenance is off unless Mail:MaintenanceEnabled.</summary>
public static class MailConfiguration
{
    public const string Enabled = "Mail:Enabled", MaintenanceEnabled = "Mail:MaintenanceEnabled";

    public static IServiceCollection AddMailClientHosts(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            string? Name(string key) => configuration[key] is { Length: > 0 } configured
                ? HostName.Normalize(configured) ?? throw new InvalidOperationException(key + " is a host name.") : null;
            return new MailClientHosts(Name("MailPlatform:ImapHostName"), Name("MailPlatform:SubmissionHostName"));
        });
        return services;
    }

    public static IServiceCollection AddMail(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var configured = sp.GetRequiredService<IConfiguration>()["MailPlatform:MxHostName"];
            if (string.IsNullOrEmpty(configured)) return new MailHostSettings(null);
            return new MailHostSettings(HostName.Normalize(configured)
                ?? throw new InvalidOperationException("MailPlatform:MxHostName is the name of the inbound mail server."));
        });
        services.AddMailClientHosts();
        // The content store carries the notices about app passwords (OQ-031); without it none can be issued.
        services.AddSingleton(sp => new PostgresMailDirectory(sp.GetRequiredService<TenantDatabase>(),
            ContentStorageConfiguration.Create(sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<IHostEnvironment>().IsProduction()),
            sp.GetRequiredService<ILogger<PostgresMailDirectory>>()));
        services.AddSingleton<IMailDirectory>(sp => sp.GetRequiredService<PostgresMailDirectory>());
        services.AddSingleton<IMailIdentityDirectory>(sp => sp.GetRequiredService<PostgresMailDirectory>());
        services.AddMailIdentity();
        services.AddSingleton<MailDomainActivation>();
        services.AddSingleton<IDomainMailCapabilities>(sp => sp.GetRequiredService<IConfiguration>().GetValue<bool>(Enabled)
            ? new PostgresDomainMailCapabilities(sp.GetRequiredService<TenantDatabase>(), sp.GetRequiredService<MailHostSettings>(),
                sp.GetRequiredService<MailClientHosts>(),
                sp.GetRequiredService<MailUserSettings>().PublicUrl is { Port: 443 } page ? page.IdnHost : null)
            : new NoDomainMailCapabilities());
        services.AddHostedService<MailMaintenanceHostedService>();
        return services;
    }
}
