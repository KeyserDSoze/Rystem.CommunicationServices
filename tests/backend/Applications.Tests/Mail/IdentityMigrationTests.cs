using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 68 database with mail users, audit and DNS settings gains identity sign-in, the mail settings
/// page and service records, and keeps everything it had.</summary>
public sealed class IdentityMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Existing_data_survives_the_upgrade_and_the_migration_can_be_repeated()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 68);
        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            return await command.ExecuteScalarAsync();
        }
        var (tenant, principal, connectionId, administrator) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Scalar($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO mail_principals(tenant_id,id,login,display_name) VALUES ('{tenant}','{principal}','anna','Anna');
            INSERT INTO mail_app_passwords(tenant_id,id,principal_id,name,selector,salt,iterations,digest,scopes)
                VALUES ('{tenant}',gen_random_uuid(),'{principal}','Old',repeat('a',8),decode(repeat('00',16),'hex'),210000,
                    decode(repeat('00',32),'hex'),1);
            INSERT INTO mail_audit(tenant_id,actor_administrator_id,action,subject_id)
                VALUES ('{tenant}','{administrator}','app_password.issued',gen_random_uuid());
            INSERT INTO email_dns_connections(tenant_id,id,provider,credential_kind,zone_resource,zone_name,record_types,status)
                VALUES ('{tenant}','{connectionId}',1,1,'/subscriptions/x/zones/acme.org','acme.org',ARRAY['TXT','MX'],'active');
            """);
        Task Upgraded(string types) => Scalar($"UPDATE email_dns_connections SET record_types = {types}");
        await Assert.ThrowsAsync<PostgresException>(() => Upgraded("ARRAY['TXT','MX','SRV']"));

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(PostgresAdministratorStore.SchemaVersion, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.True(PostgresAdministratorStore.SchemaVersion >= 69);
        // Repeated on a database that already has it.
        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration069", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Scalar(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));

        Assert.Equal(1L, await Scalar("SELECT count(*) FROM mail_app_passwords WHERE revoked_at IS NULL"));
        Assert.Equal(1L, await Scalar($"SELECT count(*) FROM mail_audit WHERE actor_administrator_id = '{administrator}'"));
        await Upgraded("ARRAY['TXT','MX','SRV']");
        await Assert.ThrowsAsync<PostgresException>(() => Upgraded("ARRAY['TXT','CNAME']"));
        // A change in the audit trail names exactly one actor.
        await Assert.ThrowsAsync<PostgresException>(() => Scalar(
            $"INSERT INTO mail_audit(tenant_id,action,subject_id) VALUES ('{tenant}','user.changed',gen_random_uuid())"));
    }
}
