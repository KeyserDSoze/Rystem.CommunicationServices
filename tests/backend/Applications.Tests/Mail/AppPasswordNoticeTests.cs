using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using MimeKit;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A mail user is told when an administrator creates or revokes an app password of theirs (OQ-031).</summary>
public sealed class AppPasswordNoticeTests : TransportFixture
{
    private const string Mail = "/api/admin/mail", Address = "anna@mail.test";
    private MailLab lab = null!;
    private Guid tenant, domain, user;

    private static string Passwords(Guid principal) => $"{Mail}/users/{principal}/app-passwords";

    private Dictionary<string, string?> Settings(string? folder = null) => new()
    {
        ["Mail:Enabled"] = "true", ["ContentStorage:Mode"] = "Local", ["ContentStorage:Local:Path"] = folder ?? lab.Folder,
        ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
        ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(lab.Key)
    };

    private async Task<(WebApplicationFactory<Program> Host, TestBrowser Admin)> StartAsync(
        Func<Dictionary<string, string?>, Dictionary<string, string?>>? change = null, bool mailbox = true)
    {
        lab = await MailLab.CreateAsync(ScopedConnection, schema);
        var settings = Settings();
        var host = Host(change?.Invoke(settings) ?? settings);
        var admin = await PlatformAsync(host);
        tenant = await lab.ScalarAsync<Guid>("SELECT id FROM tenants WHERE name = 'Default'");
        domain = await lab.DomainAsync(tenant, "mail.test");
        user = await lab.PrincipalAsync(tenant);
        if (mailbox) await lab.MailboxAsync(tenant, domain, Address, user);
        return (host, admin);
    }

    private Task<(HttpStatusCode, System.Text.Json.JsonElement)> CreateAsync(TestBrowser admin, string name = "Office laptop") =>
        SendAsync(admin, Passwords(user), new { name, scopes = new[] { "imap", "smtp" }, expiresInDays = 30 });

    /// <summary>The messages of the Inbox, oldest first, decrypted from the content store.</summary>
    private async Task<List<MimeMessage>> InboxAsync()
    {
        var references = new List<ContentReference>();
        await using (var command = lab.Owner.CreateCommand("""
            SELECT c.tenant_id, c.id, c.length, c.sha256, c.envelope FROM mail_entries e
            JOIN mail_folders f ON f.id = e.folder_id AND f.special = 1
            JOIN mail_content c ON c.tenant_id = e.tenant_id AND c.id = e.content_id AND c.stored
            ORDER BY e.uid
            """))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                references.Add(new(new(reader.GetGuid(0), reader.GetGuid(1)), reader.GetInt64(2), reader.GetString(3),
                    reader.GetFieldValue<byte[]>(4)));
        var messages = new List<MimeMessage>();
        foreach (var reference in references)
        {
            await using var stream = await lab.Content.OpenReadAsync(reference, 0, default);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            copy.Position = 0;
            messages.Add(await MimeMessage.LoadAsync(copy));
        }
        return messages;
    }

    private Task<long> CountAsync(string table) => lab.ScalarAsync<long>("SELECT count(*) FROM " + table);

    [Fact]
    public async Task Creating_an_app_password_puts_a_notice_without_the_secret_in_the_user_inbox()
    {
        var (host, admin) = await StartAsync();
        await using var _ = lab;
        await using var __ = host;
        using var ___ = admin;

        var (status, created) = await CreateAsync(admin);

        Assert.True(status == HttpStatusCode.Created, $"{status}: {created}");
        var password = created.GetProperty("password").GetString()!;
        var notice = Assert.Single(await InboxAsync());
        Assert.Equal("postmaster@mail.test", Assert.Single(notice.From.Mailboxes).Address);
        Assert.Equal(Address, Assert.Single(notice.To.Mailboxes).Address);
        Assert.Equal("auto-generated", notice.Headers["Auto-Submitted"]);
        Assert.Contains("app password", notice.Subject, StringComparison.OrdinalIgnoreCase);
        var text = notice.TextBody!;
        Assert.Contains("\"Office laptop\"", text);
        Assert.Contains("IMAP", text);
        Assert.Contains("SMTP", text);
        Assert.Contains(DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd"), text);
        // English and Italian: the language of the reader is not known.
        Assert.Contains("password per le app", text);
        // Nothing of the secret, in any form, is in the message.
        var whole = notice + text;
        Assert.DoesNotContain(password, whole);
        Assert.DoesNotContain(password[12..], whole);
        Assert.DoesNotContain(password[^8..], whole);
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT refs::bigint FROM mail_content"));
    }

    [Fact]
    public async Task Revoking_puts_a_second_notice()
    {
        var (host, admin) = await StartAsync();
        await using var _ = lab;
        await using var __ = host;
        using var ___ = admin;
        var (_, created) = await CreateAsync(admin);

        Assert.Equal(HttpStatusCode.NoContent,
            await admin.PostAsync($"{Mail}/app-passwords/{created.GetProperty("id").GetGuid()}/revoke", new { }));

        var notices = await InboxAsync();
        Assert.Equal(2, notices.Count);
        Assert.Contains("revoked", notices[1].Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"Office laptop\"", notices[1].TextBody);
    }

    [Fact]
    public async Task A_user_without_a_mailbox_of_their_own_cannot_be_told_and_gets_no_app_password()
    {
        var (host, admin) = await StartAsync(mailbox: false);
        await using var _ = lab;
        await using var __ = host;
        using var ___ = admin;

        var (status, body) = await CreateAsync(admin);

        Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}");
        Assert.Equal("mail_user_without_mailbox", body.GetProperty("code").GetString());
        Assert.Equal(0L, await CountAsync("mail_app_passwords"));
        Assert.Equal(0L, await CountAsync("mail_content"));
    }

    [Fact]
    public async Task Without_content_storage_no_app_password_is_created()
    {
        var (host, admin) = await StartAsync(settings => new() { ["Mail:Enabled"] = "true" });
        await using var _ = lab;
        await using var __ = host;
        using var ___ = admin;

        var (status, body) = await CreateAsync(admin);

        Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}");
        Assert.Equal("mail_notice_unavailable", body.GetProperty("code").GetString());
        Assert.Equal(0L, await CountAsync("mail_app_passwords"));
    }

    [Fact]
    public async Task A_store_that_fails_refuses_creation_but_never_stops_a_revocation()
    {
        var file = Path.GetTempFileName();
        try
        {
            var (host, admin) = await StartAsync(settings => { settings["ContentStorage:Local:Path"] = file; return settings; });
            await using var _ = lab;
            await using var __ = host;
            using var ___ = admin;

            var (status, body) = await CreateAsync(admin);
            Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}");
            Assert.Equal("mail_notice_unavailable", body.GetProperty("code").GetString());
            Assert.Equal(0L, await CountAsync("mail_app_passwords"));

            var (credential, _) = await lab.AppPasswordAsync(tenant, user);
            Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Mail}/app-passwords/{credential}/revoke", new { }));
            Assert.Equal(1L, await CountAsync("mail_app_passwords WHERE revoked_at IS NOT NULL"));
            Assert.Equal(0L, await CountAsync("mail_entries"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task A_full_mailbox_still_receives_the_notice()
    {
        var (host, admin) = await StartAsync();
        await using var _ = lab;
        await using var __ = host;
        using var ___ = admin;
        await lab.ExecuteAsync("UPDATE mail_mailboxes SET quota_bytes = 1, quota_messages = 1");

        var (status, body) = await CreateAsync(admin);

        Assert.True(status == HttpStatusCode.Created, $"{status}: {body}");
        Assert.Single(await InboxAsync());
    }

    [Fact]
    public async Task The_tenant_role_of_the_deployment_delivers_notices_and_nothing_else_into_mailboxes()
    {
        lab = await MailLab.CreateAsync(ScopedConnection, schema);
        await using var _ = lab;
        var store = new PostgresAdministratorStore(lab.Owner);
        var (organization, administrator) = (await lab.TenantAsync(), Guid.NewGuid());
        await lab.ExecuteAsync($"""
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{organization}','{administrator}','admin','x',false,0)
            """);
        domain = await lab.DomainAsync(organization, "mail.test");
        user = await lab.PrincipalAsync(organization);
        await lab.MailboxAsync(organization, domain, Address, user);
        await using var database = new TenantDatabase(lab.Owner, await lab.RoleAsync("rystem_tenant"));
        await database.ValidateAsync(default);
        var directory = new PostgresMailDirectory(database, lab.Content);

        var (outcome, _, password) = await directory.CreateAppPasswordAsync(new MembershipActor(organization, administrator, 0),
            user, "Phone", MailScopes.Imap, null, default);

        Assert.Equal(MailOutcome.Success, outcome);
        Assert.NotNull(password);
        Assert.Single(await InboxAsync());
        await using var source = NpgsqlDataSource.Create(await lab.RoleAsync("rystem_tenant"));
        await using var forbidden = source.CreateCommand("SELECT count(*) FROM mail_entries");
        await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteScalarAsync());
        // The functions only work for the organization of the session.
        await using var other = source.CreateCommand($"SELECT rystem_mail_notice_prepare('{organization}', '{user}', gen_random_uuid())");
        Assert.True(await other.ExecuteScalarAsync() is null or DBNull);
    }

    [Fact]
    public async Task A_schema_64_database_with_app_passwords_is_upgraded_and_keeps_them()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 64);
        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            return await command.ExecuteScalarAsync();
        }
        var (organization, principal) = (Guid.NewGuid(), Guid.NewGuid());
        await Scalar($"""
            INSERT INTO tenants(id,name) VALUES ('{organization}','Upgrade');
            INSERT INTO mail_principals(tenant_id,id,login,display_name) VALUES ('{organization}','{principal}','anna','Anna');
            INSERT INTO mail_app_passwords(tenant_id,id,principal_id,name,selector,salt,iterations,digest,scopes)
                VALUES ('{organization}',gen_random_uuid(),'{principal}','Old',repeat('a',8),decode(repeat('00',16),'hex'),210000,
                    decode(repeat('00',32),'hex'),1)
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(PostgresAdministratorStore.SchemaVersion, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.True(PostgresAdministratorStore.SchemaVersion >= 65);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM mail_app_passwords WHERE revoked_at IS NULL"));
    }
}
