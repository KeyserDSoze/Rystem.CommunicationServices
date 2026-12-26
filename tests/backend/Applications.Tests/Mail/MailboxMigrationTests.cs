using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 62 database with data gains mailboxes and keeps everything it had.</summary>
public sealed class MailboxMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task A_verified_domain_can_receive_after_the_upgrade()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 62);
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            return await command.ExecuteScalarAsync();
        }
        var (tenant, domain, mailbox) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(PostgresAdministratorStore.SchemaVersion, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        // The proof the domain already had counts for inbound mail: 24 hours before it expires.
        Assert.Equal(true, await Scalar(
            "SELECT last_verified_at BETWEEN clock_timestamp()-interval '24 hours' AND clock_timestamp()-interval '22 hours' FROM email_domains"));
        await Execute($"""
            INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,quota_bytes,quota_messages)
                VALUES ('{tenant}','{mailbox}',2,'Info',1048576,100);
            INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) VALUES ('info@mail.test','{tenant}','{domain}','{mailbox}');
            INSERT INTO mail_inbound_domains(tenant_id,domain_id,name,state,postmaster_mailbox_id)
                VALUES ('{tenant}','{domain}','mail.test',2,'{mailbox}');
            """);
        Assert.Equal(6L, await Scalar("SELECT count(*) FROM mail_folders"));
        Assert.Equal(0, await Scalar("SELECT status FROM rystem_mail_resolve('info+news@mail.test')"));
        Assert.Equal(0, await Scalar("SELECT status FROM rystem_mail_resolve('postmaster@mail.test')"));
        Assert.Equal(2, await Scalar("SELECT status FROM rystem_mail_resolve('nobody@mail.test')"));
        Assert.Equal(1, await Scalar("SELECT status FROM rystem_mail_resolve('info@other.test')"));
        await Assert.ThrowsAsync<PostgresException>(() => Execute($"UPDATE email_domains SET retired=true,claimed=false WHERE id='{domain}'"));
        // Every mail table is separated by organization.
        Assert.Equal(0L, await Scalar("""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=current_schema() AND c.relkind='r' AND c.relname LIKE 'mail\_%' AND NOT c.relrowsecurity
            """));
        Assert.Equal(25L, await Scalar("""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=current_schema() AND c.relkind='r' AND c.relname LIKE 'mail\_%'
            """));
        // Every later proof, such as the DNS refresh worker's, is recorded.
        await Execute("UPDATE email_domains SET verified_until=verified_until+interval '1 hour'");
        Assert.Equal(true, await Scalar("SELECT last_verified_at > clock_timestamp()-interval '1 minute' FROM email_domains"));
        // Repeatable.
        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=63");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(6L, await Scalar("SELECT count(*) FROM mail_folders"));
        Assert.Equal(0, await Scalar("SELECT status FROM rystem_mail_resolve('info@mail.test')"));
    }
}
