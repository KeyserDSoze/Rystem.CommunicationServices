using System.Security.Cryptography;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Deployment settings of webhooks (003). Both halves are off unless asked for: administration
/// encrypts signing secrets, dispatch reads them.</summary>
public static class WebhookConfiguration
{
    public const string Enabled = "MailEvents:WebhooksEnabled", DispatchEnabled = "MailEvents:WebhookDispatchEnabled",
        KeyId = "MailEvents:SecretKeyId", Key = "MailEvents:SecretKey", Lab = "MailEvents:LabAllowPrivateDestinations",
        Refused = "MailEvents:RefusedDestinations",
        Connection = "PostgresWebhookDispatch";

    public static bool Administers(IConfiguration configuration) => configuration.GetValue<bool>(Enabled);

    public static bool Dispatches(IConfiguration configuration) => configuration.GetValue<bool>(DispatchEnabled);

    public static WebhookSecretProtector Protector(IConfiguration configuration)
    {
        var id = configuration[KeyId];
        var value = configuration[Key];
        if (string.IsNullOrEmpty(id) || value is null || value.Length != 44)
            throw new InvalidOperationException("Webhooks require a 256-bit secret key (MailEvents:SecretKey) and its identifier.");
        if (value == configuration["EmailDkim:WrappingKeyBase64"] || value == configuration[EmailDeliveryConfiguration.CredentialKey])
            throw new InvalidOperationException("The webhook secret key must be a key of its own.");
        byte[]? key = null;
        try
        {
            key = Convert.FromBase64String(value);
            return new WebhookSecretProtector(id, key);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("Invalid webhook secret key configuration.");
        }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Private destinations and other ports are for tests and local development only (003-FR-019).</summary>
    public static WebhookDestinationOptions Destinations(IConfiguration configuration, IHostEnvironment environment)
    {
        var lab = configuration.GetValue<bool>(Lab);
        if (lab && !environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            throw new InvalidOperationException("Lab webhook destinations cannot be enabled in production.");
        return new(lab, lab);
    }

    public static IServiceCollection AddWebhooks(this IServiceCollection services)
    {
        services.AddSingleton(sp => RefusedDestinations.Parse(sp.GetRequiredService<IConfiguration>()[Refused],
            sp.GetRequiredService<IHostResolver>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => Destinations(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>()) with { Refused = sp.GetRequiredService<RefusedDestinations>() });
        services.AddSingleton<IWebhookSecretProtector>(sp => Protector(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp => new WebhookRules(sp.GetRequiredService<WebhookDestinationOptions>().AllowPrivate,
            sp.GetRequiredService<RefusedDestinations>()));
        services.AddSingleton<IWebhookEndpointStore, PostgresWebhookEndpointStore>();
        services.AddSingleton<WebhookEndpointService>();
        services.AddSingleton(sp => new PostgresWebhookDeliveryStore(DatabaseSources.Create(sp, Connection)));
        services.AddSingleton<IWebhookSender>(sp => new SafeWebhookClient(sp.GetRequiredService<IHostResolver>(),
            sp.GetRequiredService<WebhookDestinationOptions>()));
        services.AddSingleton(sp => new WebhookDispatchService(sp.GetRequiredService<PostgresWebhookDeliveryStore>(),
            sp.GetRequiredService<IWebhookSender>(), sp.GetRequiredService<IWebhookSecretProtector>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService<WebhookDispatchHostedService>();
        return services;
    }
}
