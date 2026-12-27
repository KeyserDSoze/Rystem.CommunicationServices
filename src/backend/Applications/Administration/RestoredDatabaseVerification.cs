using Npgsql;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Applications.Marketplace;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Marketplace;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Restricted database capability checks only. Does not initialize or start any service.</summary>
public static class RestoredDatabaseVerification
{
    public static async Task<int> ValidateAsync(IServiceProvider services,IConfiguration configuration,CancellationToken ct)
    {
        if(!configuration.GetValue("Administration:Enabled",true) ||
            configuration.GetValue<bool>("Administration:InitializeOnly") ||
            configuration.GetValue<bool>("Administration:AllowDevelopmentDefaults") ||
            !string.IsNullOrEmpty(configuration["Administration:InitialPassword"]))
            throw new InvalidOperationException("Explicit restricted verification configuration required.");
        var runtime=services.GetRequiredService<NpgsqlDataSource>();
        var tenant=services.GetRequiredService<TenantDatabase>();
        await RuntimeDatabaseGuard.ValidateAsync(runtime,tenant,ct);
        if(await services.GetRequiredService<IAdministratorStore>().FindBootstrapAsync() is null)
            throw new InvalidOperationException("Restored database is not initialized.");
        ct.ThrowIfCancellationRequested();
        var roles=2;
        var marketplace=MarketplaceRoles.Read(configuration);
        if(marketplace.Webhook || marketplace.Workers)
        {
            await services.GetRequiredService<PostgresMarketplaceStore>().ValidateAsync(ct);
            roles++;
        }
        if(EmailTemplatesConfiguration.Enabled(configuration))
            await services.GetRequiredService<Rystem.CommunicationServices.Infrastructures.Templates.PostgresTemplateStore>()
                .ValidateAsync(ct);
        if(configuration.GetValue<bool>("EmailPublicApi:Enabled"))
        {
            await services.ValidatePublicEmailApiAsync(ct);
            roles+=5;
        }
        if(EmailWorkerDefaults.Enabled(configuration,EmailWorkerDefaults.DnsRefresh))
        {
            await services.GetRequiredService<PostgresDnsRefreshStore>().ValidateAsync(runtime,tenant,ct);
            roles++;
        }
        if(EmailWorkerDefaults.Enabled(configuration,EmailWorkerDefaults.Retention))
        {
            await services.GetRequiredService<PostgresOutboxRetentionStore>().ValidateAsync(runtime,tenant,ct);
            roles++;
        }
        if(services.GetRequiredService<Rystem.CommunicationServices.Business.Mail.Dns.DnsProvisioningSettings>().Any)
        {
            await services.GetRequiredService<Rystem.CommunicationServices.Infrastructures.Dns.PostgresDnsOperationQueue>()
                .ValidateAsync(runtime,tenant,ct);
            roles++;
        }
        if(configuration.GetValue<bool>("EmailOutbox:DispatchEnabled"))
        {
            await services.GetRequiredService<PostgresDeliveryStore>().ValidateAsync(runtime,tenant,ct);
            await services.GetRequiredService<PostgresDkimSigningStore>().ValidateAsync(runtime,tenant,ct);
            roles+=2;
        }
        if(WebhookConfiguration.Dispatches(configuration))
        {
            await services.GetRequiredService<PostgresWebhookDeliveryStore>().ValidateAsync(runtime,tenant,ct);
            roles++;
        }
        if(configuration.GetValue<bool>("EmailDsn:IntakeEnabled"))
        {
            await services.GetRequiredService<PostgresFeedbackCorrelationStore>().ValidateAsync(runtime,tenant,ct);
            await services.GetRequiredService<PostgresRecipientBounceStore>().ValidateAsync(runtime,tenant,ct);
            roles+=2;
        }
        if(configuration.GetValue<bool>(Mail.MailUserConfiguration.Enabled))
        {
            await services.GetRequiredService<PostgresMailUser>().ValidateAsync(ct);
            roles++;
        }
        if(configuration.GetValue<bool>(Mail.MailConfiguration.MaintenanceEnabled))
        {
            await using var maintenance=new PostgresMailMaintenanceStore(
                configuration.GetConnectionString("PostgresMailMaintenance") ??
                throw new InvalidOperationException("ConnectionStrings:PostgresMailMaintenance required."));
            await maintenance.ValidateAsync(ct);
            roles++;
        }
        return roles;
    }
}
