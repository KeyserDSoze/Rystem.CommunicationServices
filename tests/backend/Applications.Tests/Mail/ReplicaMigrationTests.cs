using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 69 database with queued mail and delivery hosts gains what several replicas need, and loses
/// nothing.</summary>
public sealed class ReplicaMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Upgrade_keeps_queued_mail_and_hosts_and_can_run_again()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 69);
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            await command.ExecuteNonQueryAsync();
        }
        async Task<string> Text(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        var (tenant, domain, sender, message, unit) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@mail.test');
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                    sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body)
                VALUES ('{tenant}','{message}','portal_test','{sender}','{domain}','sender@mail.test','mail.test',0,0,0,
                    'queued',sha256('q'::bytea),ARRAY['first@example.org'],'Subject','Body');
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ('{tenant}','{message}','{unit}',1,clock_timestamp()+interval '1 day');
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                VALUES ('{tenant}','{message}',1,'{unit}');
            INSERT INTO email_delivery_nodes(name,local_addresses,kinds) VALUES ('mail-vm',ARRAY['10.0.0.4'],ARRAY[1,3]);
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        const string summary = """
            SELECT concat_ws(' ',
                (SELECT max(version) FROM rystem_schema_migrations),
                rystem_delivery_backlog(ARRAY[1,2]),
                rystem_delivery_direct_ready('mail-vm',ARRAY['10.0.0.4']),
                (SELECT count(*) FROM email_outbox_deliveries),
                (SELECT string_agg(name,',') FROM email_delivery_nodes))
            """;
        var expected = $"{PostgresAdministratorStore.SchemaVersion} 1 t 1 mail-vm";
        Assert.Equal(70, PostgresAdministratorStore.SchemaVersion);
        Assert.Equal(expected, await Text(summary));

        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=70");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(expected, await Text(summary));
    }
}
