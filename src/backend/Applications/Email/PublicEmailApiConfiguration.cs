using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Explicit opt-in. No ambient fallback to privileged/admin connection strings.</summary>
public static class PublicEmailApiConfiguration
{
    public static void AddPublicEmailApi(this IServiceCollection services)
    {
        services.AddSingleton<PublicEmailRequestBudget>();
        services.AddSingleton(sp=>new PostgresApiKeyIngressStore(DatabaseSources.Create(sp,"PostgresApiKeyIngress")));
        services.AddSingleton(sp=>new PostgresApiKeyAuthenticationStore(DatabaseSources.Create(sp,"PostgresApiKeyAuthentication")));
        services.AddSingleton(sp=>new PostgresApiKeySendAuthorizationStore(DatabaseSources.Create(sp,"PostgresApiKeySendAuthorization")));
        services.AddSingleton(sp=>new PostgresEmailOutboxStore(DatabaseSources.Create(sp,"PostgresEmailOutbox"),
            EmailTemplatesConfiguration.Enabled(sp.GetRequiredService<IConfiguration>())));
        services.AddSingleton<ITemplateSendStore>(sp=>sp.GetRequiredService<PostgresEmailOutboxStore>());
        services.AddSingleton(sp=>new TemplatedSendService(sp.GetRequiredService<ITemplateSendStore>(),
            sp.GetRequiredService<TemplateCompiler>(),sp.GetRequiredService<DomainAdmissionPolicy>(),
            sp.GetRequiredService<PostgresEmailOutboxStore>(),sp.GetService<OutgoingContentCheck>(),
            EmailAttachmentsConfiguration.Enabled(sp.GetRequiredService<IConfiguration>())));
        services.AddSingleton(sp=>new PostgresOutboxStatusStore(DatabaseSources.Create(sp,"PostgresOutboxStatus")));
        services.AddSingleton(sp=>new ApiKeyIngress(sp.GetRequiredService<PostgresApiKeyIngressStore>(),
            new ApiKeyAuthenticationService(sp.GetRequiredService<PostgresApiKeyAuthenticationStore>()),
            sp.GetRequiredService<IConfiguration>()["EmailPublicApi:TrustedProxyAddress"] is { } proxy?
                new TrustedPublicProxy(proxy):null));
        services.AddSingleton(sp=>new ApiKeySendAuthorizationService(sp.GetRequiredService<PostgresApiKeySendAuthorizationStore>(),
            sp.GetRequiredService<DomainAdmissionPolicy>()));
        services.AddSingleton(sp=>new EmailOutboxService(sp.GetRequiredService<PostgresEmailOutboxStore>(),
            sp.GetRequiredService<DomainAdmissionPolicy>(),sp.GetRequiredService<PostgresEmailOutboxStore>(),
            sp.GetService<OutgoingContentCheck>(),EmailAttachmentsConfiguration.Enabled(sp.GetRequiredService<IConfiguration>())));
        services.AddSingleton(sp=>new UnsubscribeService(sp.GetRequiredService<PostgresEmailOutboxStore>()));
        services.AddSingleton(sp=>new OutboxStatusService(sp.GetRequiredService<PostgresOutboxStatusStore>()));
    }

    public static async Task ValidatePublicEmailApiAsync(this IServiceProvider services,CancellationToken ct=default)
    {
        _=services.GetRequiredService<ApiKeyIngress>();
        var runtime=services.GetRequiredService<NpgsqlDataSource>();
        var tenant=services.GetRequiredService<TenantDatabase>();
        // Each existing guard requires its exact restricted function set, no
        // table grants or role membership and distinct runtime/tenant identity.
        await services.GetRequiredService<PostgresApiKeyIngressStore>().ValidateAsync(runtime,tenant,ct);
        await services.GetRequiredService<PostgresApiKeyAuthenticationStore>().ValidateAsync(runtime,tenant,ct);
        await services.GetRequiredService<PostgresApiKeySendAuthorizationStore>().ValidateAsync(runtime,tenant,ct);
        await services.GetRequiredService<PostgresEmailOutboxStore>().ValidateAsync(runtime,tenant,ct);
        await services.GetRequiredService<PostgresOutboxStatusStore>().ValidateAsync(runtime,tenant,ct);
    }
}
