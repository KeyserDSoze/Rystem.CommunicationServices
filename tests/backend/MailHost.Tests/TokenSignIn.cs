using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;
using Rystem.CommunicationServices.Tests.Mail;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>A clock a test can push forward; waits and deadlines stay real.</summary>
internal sealed class ShiftedClock : TimeProvider
{
    public TimeSpan Offset { get; set; }
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>An organization with a synthetic identity provider and a user linked to one of its subjects, and a mail
/// role that asks that provider.</summary>
internal static class TokenSignIn
{
    public static async Task<Guid> LinkAsync(MailLab lab, Guid tenant, Guid principal, FakeIdentityProvider provider,
        string subject = "subject-anna")
    {
        var (providerId, link) = (Guid.NewGuid(), Guid.NewGuid());
        await lab.ExecuteAsync($"""
            INSERT INTO mail_identity_providers(tenant_id,id,name,issuer,client_id,audiences,required_scope,algorithms)
            VALUES ('{tenant}','{providerId}','Contoso','{provider.Issuer}','web-client',ARRAY['api://mail'],'mail.access',ARRAY['RS256']);
            INSERT INTO mail_identity_links(tenant_id,id,principal_id,provider_id,subject,created_by)
            VALUES ('{tenant}','{link}','{principal}','{providerId}','{subject}','administrator')
            """);
        return link;
    }

    public static WebApplicationFactory<Program> With(WebApplicationFactory<Program> host, FakeIdentityProvider provider,
        TimeProvider clock) => host.WithWebHostBuilder(x => x.ConfigureServices(services =>
    {
        services.AddSingleton(clock);
        services.AddSingleton<ITenantTokenValidator>(new OidcProviderClient(provider, clock));
    }));
}
