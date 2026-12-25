using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 60 database with queued mail gains direct delivery, off, and loses nothing.</summary>
public sealed class DirectMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Upgrade_keeps_queued_mail_and_leaves_direct_delivery_off()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 60);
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
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
            INSERT INTO email_transport_policies(tenant_id,revision) VALUES ('{tenant}',3);
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                    sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body)
                VALUES ('{tenant}','{message}','portal_test','{sender}','{domain}','sender@mail.test','mail.test',0,0,0,
                    'queued',sha256('q'::bytea),ARRAY['first@example.org','second@example.net'],'Subject','Body');
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ('{tenant}','{message}','{unit}',1,clock_timestamp()+interval '1 day');
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                VALUES ('{tenant}','{message}',1,'{unit}'),('{tenant}','{message}',2,'{unit}');
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        const string summary = """
            SELECT concat_ws(' ',
                (SELECT max(version) FROM rystem_schema_migrations),
                (SELECT concat_ws(':',enabled,return_path_label) FROM email_direct_settings),
                (SELECT concat_ws(':',count(DISTINCT delivery_id),count(*)) FROM email_outbox_recipients),
                (SELECT concat_ws(':',allow_direct,direct_paused,revision) FROM email_transport_policies),
                (SELECT string_agg(selected_kind::text,',') FROM email_transport_configurations))
            """;
        var expected = $"{PostgresAdministratorStore.SchemaVersion} f:bounce 1:2 f:f:3 1";
        Assert.Equal(expected, await Text(summary));

        await Execute("UPDATE email_direct_settings SET return_path_label='returns'");
        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=61");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(expected.Replace("bounce", "returns", StringComparison.Ordinal), await Text(summary));
    }
}
