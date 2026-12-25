using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 61 database with sent mail gains bounce recording and changes nothing else.</summary>
public sealed class FeedbackMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Mail_sent_before_the_upgrade_can_bounce_after_it()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 61);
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
        var (tenant, domain, sender, message, unit, token) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@mail.test');
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                    sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body,state,completed_at)
                VALUES ('{tenant}','{message}','portal_test','{sender}','{domain}','sender@mail.test','mail.test',0,0,0,
                    'sent',sha256('s'::bytea),ARRAY['first@example.org'],'Subject','Body','sent',clock_timestamp());
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,state,expires_at,return_path_token,completed_at)
                VALUES ('{tenant}','{message}','{unit}',3,'accepted',clock_timestamp()+interval '1 day','{token}',clock_timestamp());
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id,state)
                VALUES ('{tenant}','{message}',1,'{unit}','accepted');
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(PostgresAdministratorStore.SchemaVersion, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.Equal(true, await Scalar("SELECT rystem_feedback_accepts('bounce.mail.test')"));
        Assert.Equal(1, await Scalar($"SELECT rystem_feedback_record('{token}','bounce.mail.test','first@example.org',true,3)"));
        Assert.Equal("first@example.org", await Scalar("SELECT address FROM email_recipient_suppressions"));
        // Repeatable.
        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=62");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(2, await Scalar($"SELECT rystem_feedback_record('{token}','bounce.mail.test','first@example.org',true,3)"));
    }
}
