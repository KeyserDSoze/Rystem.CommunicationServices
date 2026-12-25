using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A migrated schema with mail data and login roles that hold exactly the grants of deploy/database.</summary>
public sealed class MailLab : IAsyncDisposable
{
    private readonly string scoped, schema, password = Guid.NewGuid().ToString("N");
    private readonly List<string> roles = [];
    public string Folder { get; } = Directory.CreateTempSubdirectory("mail").FullName;
    public NpgsqlDataSource Owner { get; }
    public IContentStore Content { get; }
    /// <summary>The key "k1" of the content, for a process that reads the same folder.</summary>
    public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);

    private MailLab(string scoped, string schema)
    {
        this.scoped = scoped;
        this.schema = schema;
        Owner = NpgsqlDataSource.Create(scoped);
        Content = new EncryptedContentStore(new LocalContentBackend(Folder),
            new ContentKeys("k1", new Dictionary<string, byte[]> { ["k1"] = Key }));
    }

    public static async Task<MailLab> CreateAsync(string scopedConnection, string schema)
    {
        var lab = new MailLab(scopedConnection, schema);
        await new PostgresAdministratorStore(lab.Owner).MigrateAsync();
        return lab;
    }

    /// <summary>A connection string for a new role with the grants of the given files of deploy/database.</summary>
    public async Task<string> RoleAsync(string name, params string[] optional)
    {
        var role = name + "_" + Guid.NewGuid().ToString("N")[..12];
        await ExecuteAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS");
        roles.Add(role);
        foreach (var file in optional.Select(x => Path.Combine("optional", x)).Prepend(Path.Combine("roles", name)))
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(Root(), "deploy", "database", file + ".sql"));
            await ExecuteAsync(sql.Replace("rystem.", schema + ".", StringComparison.Ordinal)
                .Replace("SCHEMA rystem", "SCHEMA " + schema, StringComparison.Ordinal)
                .Replace("TO " + name, "TO " + role, StringComparison.Ordinal));
        }
        return new NpgsqlConnectionStringBuilder(scoped) { Username = role, Password = password, Pooling = false }.ConnectionString;
    }

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Rystem.CommunicationServices.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Owner.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = Owner.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async Task<Guid> TenantAsync(string name = "Acme")
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO tenants(id,name) VALUES ('{id}','{name}')");
        return id;
    }

    public async Task<Guid> DomainAsync(Guid tenant, string name, bool receiving = false, Guid? postmaster = null)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{id}','{name}',repeat('x',84),true,clock_timestamp()+interval '1 hour')
            """);
        if (receiving) await ReceiveAsync(tenant, id, name, postmaster!.Value);
        return id;
    }

    public Task ReceiveAsync(Guid tenant, Guid domain, string name, Guid postmaster) => ExecuteAsync($"""
        INSERT INTO mail_inbound_domains(tenant_id,domain_id,name,state,postmaster_mailbox_id)
            VALUES ('{tenant}','{domain}','{name}',2,'{postmaster}')
        """);

    public async Task<Guid> PrincipalAsync(Guid tenant, string login = "anna")
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO mail_principals(tenant_id,id,login,display_name) VALUES ('{tenant}','{id}','{login}','{login}')");
        return id;
    }

    public async Task<Guid> MailboxAsync(Guid tenant, Guid domain, string address, Guid? owner = null,
        long quotaBytes = 100_000_000, long quotaMessages = 10_000)
    {
        var id = Guid.NewGuid();
        var kind = owner is null ? 2 : 1;
        var principal = owner is null ? "NULL" : $"'{owner}'";
        await ExecuteAsync($"""
            INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,owner_principal_id,quota_bytes,quota_messages)
                VALUES ('{tenant}','{id}',{kind},'{address.Split('@')[0]}',{principal},{quotaBytes},{quotaMessages});
            INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) VALUES ('{address}','{tenant}','{domain}','{id}');
            """);
        return id;
    }

    public async Task<(Guid Id, string Password)> AppPasswordAsync(Guid tenant, Guid principal,
        MailScopes scopes = MailScopes.Imap | MailScopes.Smtp)
    {
        var created = AppPassword.Create();
        var id = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO mail_app_passwords(tenant_id,id,principal_id,name,selector,salt,iterations,digest,scopes)
                VALUES ('{tenant}','{id}','{principal}','Laptop','{created.Selector}',decode('{Convert.ToHexString(created.Salt)}','hex'),
                    {created.Iterations},decode('{Convert.ToHexString(created.Digest)}','hex'),{(int)scopes})
            """);
        return (id, created.Text);
    }

    public Task GrantAsync(Guid tenant, Guid mailbox, Guid principal, int rights) => ExecuteAsync(
        $"INSERT INTO mail_grants(tenant_id,mailbox_id,principal_id,rights) VALUES ('{tenant}','{mailbox}','{principal}',{rights})");

    public static MemoryStream Message(string subject = "Hello", string body = "Plain body.",
        string from = "Bob Sender <bob@sender.test>", string to = "anna@mail.test") => new(Encoding.UTF8.GetBytes(
        $"From: {from}\r\nTo: {to}\r\nSubject: {subject}\r\nDate: Fri, 25 Dec 2026 10:00:00 +0000\r\n" +
        $"Message-ID: <{Guid.NewGuid():N}@sender.test>\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{body}\r\n"));

    public async ValueTask DisposeAsync()
    {
        foreach (var role in roles)
        {
            await ExecuteAsync($"DROP OWNED BY {role}");
            await ExecuteAsync($"DROP ROLE {role}");
        }
        await Owner.DisposeAsync();
        Directory.Delete(Folder, true);
    }
}
