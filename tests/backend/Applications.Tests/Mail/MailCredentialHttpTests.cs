using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>App passwords and client connection settings in the administration API (009-FR-002, FR-003).</summary>
public sealed class MailCredentialHttpTests : TransportFixture, IDisposable
{
    private const string Mail = "/api/admin/mail", Users = Mail + "/users", Connection = Mail + "/connection";

    // An app password is issued only when its user can be told (OQ-031): content storage and a mailbox of their own.
    private readonly string content = Directory.CreateTempSubdirectory("notices").FullName;

    private WebApplicationFactory<Program> MailHost(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Mail:Enabled"] = "true", ["MailPlatform:MxHostName"] = "mx.platform.test", ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = content, ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(new byte[32])
        };
        foreach (var (key, value) in extra ?? []) settings[key] = value;
        return Host(settings);
    }

    private static string Passwords(Guid user) => $"{Users}/{user}/app-passwords";

    private async Task<Guid> UserAsync(TestBrowser browser, string login = "anna")
    {
        var (status, result) = await SendAsync(browser, Users, new { login, displayName = login });
        Assert.Equal(HttpStatusCode.Created, status);
        var user = result.GetProperty("id").GetGuid();
        var tenant = (Guid)(await ScalarAsync($"SELECT tenant_id FROM mail_principals WHERE id='{user}'"))!;
        var (domain, mailbox) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync($"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','{login}.test',repeat('x',84),true,clock_timestamp()+interval '1 hour')
            """);
        await ExecuteAsync($"""
            INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,owner_principal_id,quota_bytes,quota_messages)
                VALUES ('{tenant}','{mailbox}',1,'{login}','{user}',1000000,100)
            """);
        await ExecuteAsync($"INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) VALUES ('{login}@{login}.test','{tenant}','{domain}','{mailbox}')");
        return user;
    }

    public void Dispose() => Directory.Delete(content, true);

    [Fact]
    public async Task An_app_password_is_shown_once_and_only_its_slow_digest_is_stored()
    {
        await using var host = MailHost();
        using var admin = await PlatformAsync(host);
        var user = await UserAsync(admin);

        var (status, created) = await SendAsync(admin, Passwords(user), new { name = " Phone ", scopes = new[] { "imap", "smtp" }, expiresInDays = 30 });

        Assert.True(status == HttpStatusCode.Created, $"{status}: {created}");
        var password = created.GetProperty("password").GetString()!;
        var parsed = AppPassword.TryParse(password)!;
        var listed = (await ReadAsync(admin, Passwords(user))).GetProperty("appPasswords");
        var entry = Assert.Single(listed.EnumerateArray());
        Assert.Equal("Phone", entry.GetProperty("name").GetString());
        Assert.Equal(["imap", "smtp"], entry.GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(JsonValueKind.String, entry.GetProperty("expiresAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("revokedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("lastUsedAt").ValueKind);
        Assert.DoesNotContain(password, listed.ToString());
        Assert.DoesNotContain(password[12..], (string)(await ScalarAsync("SELECT row_to_json(p)::text FROM mail_app_passwords p"))!);
        var salt = (byte[])(await ScalarAsync("SELECT salt FROM mail_app_passwords"))!;
        var digest = (byte[])(await ScalarAsync("SELECT digest FROM mail_app_passwords"))!;
        Assert.True(parsed.Matches(salt, (int)(await ScalarAsync("SELECT iterations FROM mail_app_passwords"))!, digest));

        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Mail}/app-passwords/{id}/revoke", new { }));
        Assert.Equal(JsonValueKind.String,
            (await ReadAsync(admin, Passwords(user))).GetProperty("appPasswords")[0].GetProperty("revokedAt").ValueKind);
        Assert.Equal("app_password.issued,app_password.revoked", await ScalarAsync(
            $"SELECT string_agg(action, ',' ORDER BY action) FROM mail_audit WHERE subject_id = '{id}'"));
    }

    [Fact]
    public async Task Requests_are_checked_limited_to_twenty_active_and_protected()
    {
        await using var host = MailHost();
        using var admin = await PlatformAsync(host);
        var user = await UserAsync(admin);
        foreach (var body in new object[]
                 {
                     new { name = "", scopes = new[] { "imap" } }, new { name = "x", scopes = Array.Empty<string>() },
                     new { name = "x", scopes = new[] { "pop3" } }, new { name = "x", scopes = new[] { "imap" }, expiresInDays = 0 },
                     new { name = "x", scopes = new[] { "imap" }, password = "chosen-by-hand" }
                 })
            Assert.Equal(HttpStatusCode.BadRequest, await admin.PostAsync(Passwords(user), body));
        Assert.Equal(HttpStatusCode.NotFound, await admin.PostAsync(Passwords(Guid.NewGuid()), new { name = "x", scopes = new[] { "imap" } }));

        var ids = new List<Guid>();
        for (var i = 0; i < 20; i++)
        {
            var (status, created) = await SendAsync(admin, Passwords(user), new { name = "p" + i, scopes = new[] { "imap" } });
            Assert.Equal(HttpStatusCode.Created, status);
            ids.Add(created.GetProperty("id").GetGuid());
        }
        Assert.Equal("limit_reached", await CodeAsync(admin, Passwords(user), new { name = "one more", scopes = new[] { "imap" } }, HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Mail}/app-passwords/{ids[0]}/revoke", new { }));
        Assert.Equal(HttpStatusCode.Created, await admin.PostAsync(Passwords(user), new { name = "again", scopes = new[] { "imap" } }));

        using var anonymous = new TestBrowser(host, "203.0.113.9");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Passwords(user))).StatusCode);
        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        using var refused = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(raw, Passwords(user), new { });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var (_, other) = await TenantAsync(host, admin, "Other");
        using var _ = other;
        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(HttpMethod.Get, Passwords(user))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await other.PostAsync(Passwords(user), new { name = "x", scopes = new[] { "imap" } }));
        Assert.Equal(HttpStatusCode.NotFound, await other.PostAsync($"{Mail}/app-passwords/{ids[1]}/revoke", new { }));
    }

    [Fact]
    public async Task The_connection_settings_name_the_servers_a_mail_program_needs()
    {
        await using (var none = MailHost())
        {
            using var admin = await PlatformAsync(none);
            var empty = await ReadAsync(admin, Connection);
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("imap").ValueKind);
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("submission").ValueKind);
        }
        await using var host = MailHost(new()
        {
            ["MailPlatform:ImapHostName"] = "imap.platform.test", ["MailPlatform:SubmissionHostName"] = "smtp.platform.test"
        });
        using var administrator = await PlatformAsync(host);

        var settings = await ReadAsync(administrator, Connection);

        Assert.Equal("""{"host":"imap.platform.test","port":993,"security":"tls"}""", settings.GetProperty("imap").GetRawText());
        Assert.Equal("""{"host":"smtp.platform.test","port":465,"security":"tls","startTlsPort":587}""",
            settings.GetProperty("submission").GetRawText());
    }
}
