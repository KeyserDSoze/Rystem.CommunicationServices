using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 63 database with queued mail gains submission and keeps everything it had.</summary>
public sealed class SubmissionMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Queued_mail_survives_the_upgrade_and_the_migration_can_be_repeated()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 63);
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
        var (tenant, domain, sender, message, unit) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','s@mail.test');
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,subject,text_body)
                VALUES ('{tenant}','{message}','portal_test','{sender}','{domain}','s@mail.test','mail.test',0,0,0,'k',
                    decode(repeat('00',32),'hex'),1,ARRAY['a@example.org'],'Kept','Body');
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ('{tenant}','{message}','{unit}',1,clock_timestamp()+interval '1 day');
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                VALUES ('{tenant}','{message}',1,'{unit}');
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(PostgresAdministratorStore.SchemaVersion, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.Equal("portal_test|Kept|pending", await Scalar("SELECT concat_ws('|',origin,subject,state,content_id) FROM email_outbox"));
        // Repeated on a database that already has it.
        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration064Submission", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        // The old mail still claims, and a submitted row must have its content.
        Assert.Equal(message, await Scalar("SELECT message_id FROM rystem_delivery_claim(ARRAY[1])"));
        await Assert.ThrowsAsync<PostgresException>(() => Execute($"""
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,to_count,cc_count,
                principal_id,mailbox_id)
                VALUES ('{tenant}','{Guid.NewGuid()}','mailbox','{sender}','{domain}','s@mail.test','mail.test',0,0,0,'m',
                    decode(repeat('00',32),'hex'),4,ARRAY['a@example.org'],1,0,gen_random_uuid(),gen_random_uuid())
            """));
    }
}
