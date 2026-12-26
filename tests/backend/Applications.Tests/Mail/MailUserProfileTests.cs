using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The process that is reachable publicly where the administration is not (the MailUser profile): it has no
/// administration route, no administrative database connection and only the mail user role.</summary>
public sealed class MailUserProfileTests : PostgresHostFixture
{
    private MailLab lab = null!;

    private static Dictionary<string, string?> Certificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=application.internal", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("application.internal");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return new()
        {
            ["BackendTls:Mode"] = "ExplicitPfx", ["BackendTls:Host"] = "application.internal",
            ["BackendTls:PfxBase64"] = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, "synthetic-password")),
            ["BackendTls:Password"] = "synthetic-password"
        };
    }

    private async Task<WebApplicationFactory<Program>> HostAsync(Action<Dictionary<string, string?>>? change = null)
    {
        lab = await MailLab.CreateAsync(ScopedConnection, schema);
        var settings = Certificate();
        foreach (var (name, value) in new Dictionary<string, string?>
        {
            ["HostRuntime:Profile"] = "MailUser", ["Administration:Enabled"] = "false",
            ["MailUser:Enabled"] = "true", ["MailUser:PublicUrl"] = UserBrowser.Origin,
            ["MailUser:TrustedProxyAddress"] = "10.0.0.6",
            ["MailPlatform:ImapHostName"] = "imap.platform.test", ["MailPlatform:SubmissionHostName"] = "smtp.platform.test",
            ["ContentStorage:Mode"] = "Local", ["ContentStorage:Local:Path"] = lab.Folder,
            ["ContentStorage:Local:AllowInProduction"] = "true", ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(lab.Key),
            ["ConnectionStrings:PostgresMailUser"] = await lab.RoleAsync("rystem_mail_user")
        }) settings[name] = value;
        change?.Invoke(settings);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, PeerFilter>());
            // Early configuration: the profile is read before the host is built.
            foreach (var (name, value) in settings) builder.UseSetting(name, value);
        });
    }

    [Fact]
    public async Task The_public_process_serves_the_user_page_and_no_administration()
    {
        await using var host = await HostAsync();
        await using var _ = lab;
        var tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        var anna = await lab.PrincipalAsync(tenant);
        await lab.MailboxAsync(tenant, domain, "anna@mail.test", anna);
        var invitation = UserInvitation.Create();
        await lab.ExecuteAsync($"""
            INSERT INTO mail_user_invitations(tenant_id,id,principal_id,digest,created_by,expires_at)
            VALUES ('{tenant}',gen_random_uuid(),'{anna}',decode('{Convert.ToHexString(invitation.Digest)}','hex'),
                gen_random_uuid(),clock_timestamp()+interval '1 hour')
            """);
        var client = Client(host);

        using var health = await client.GetAsync("/api/health");
        using var ready = await client.GetAsync("/api/ready");
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (health.StatusCode, ready.StatusCode));
        foreach (var path in new[]
        {
            "/api/admin/auth/csrf", "/api/admin/auth/me", "/api/admin/organizations/current", "/api/admin/mail/users",
            "/api/admin/mail/identity-providers", "/api/emails", "/unsubscribe/x", "/api/admin"
        })
        {
            using var read = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
            using var written = await client.PostAsJsonAsync(path, new { username = "admin", password = Initial });
            Assert.Equal(HttpStatusCode.NotFound, written.StatusCode);
        }
        using var browser = new UserBrowser(host, "10.0.0.6") { Forwarded = "198.51.100.1" };
        Assert.Equal(HttpStatusCode.NoContent,
            (await browser.PostAsync("invitation", new { address = "anna@mail.test", code = invitation.Code })).Status);
        Assert.Equal("anna@mail.test", (await browser.SessionAsync())!.Value.GetProperty("address").GetString());
        var (status, created) = await browser.PostAsync("app-passwords", new { name = "Phone", scopes = new[] { "imap" } });
        Assert.Equal(HttpStatusCode.Created, status);
    }

    [Theory]
    [InlineData("ConnectionStrings:PostgresMailUser", null)]
    [InlineData("ConnectionStrings:PostgresMailUser", "owner")]
    [InlineData("MailUser:PublicUrl", null)]
    [InlineData("MailUser:PublicUrl", "http://localhost")]
    [InlineData("ContentStorage:Mode", null)]
    // Without it every visitor would count as the edge, and one could stop everybody's sign-in.
    [InlineData("MailUser:TrustedProxyAddress", null)]
    public async Task The_public_process_starts_only_as_configured(string key, string? value)
    {
        await using var host = await HostAsync(settings => settings[key] = value == "owner" ? ScopedConnection : value);
        await using var _ = lab;

        Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
    }
}
