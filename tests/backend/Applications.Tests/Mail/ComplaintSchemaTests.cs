using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Schema 74: spam complaints, on a database that already has suppressions, counts and settings.</summary>
public sealed class ComplaintSchemaTests : PostgresHostFixture
{
    [Fact]
    public async Task Complaints_about_mail_answered_before_answers_were_counted_do_not_pause()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 72);
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            var value = await command.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }
        var (tenant, domain, sender) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Before');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','s@mail.test');
            """);
        // Delivered before the upgrade: nothing counted these answers.
        var messages = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < messages.Length; i++)
        {
            var unit = Guid.NewGuid();
            await Execute($"""
                INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                    sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,subject,
                    text_body,state,completed_at)
                    VALUES ('{tenant}','{messages[i]}','portal_test','{sender}','{domain}','s@mail.test','mail.test',0,0,0,
                        'sent-{i}',decode(repeat('0{i}',32),'hex'),1,ARRAY['r{i}@example.org'],'Kept','Body','sent',
                        clock_timestamp()-interval '1 hour');
                INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,state,attempts,expires_at,completed_at)
                    VALUES ('{tenant}','{messages[i]}','{unit}',1,'accepted',1,clock_timestamp()+interval '1 day',
                        clock_timestamp()-interval '1 hour');
                INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id,state,updated_at)
                    VALUES ('{tenant}','{messages[i]}',1,'{unit}','accepted',clock_timestamp()-interval '1 hour');
                """);
        }

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        foreach (var message in messages)
            Assert.Equal(1, await Scalar($"""
                SELECT rystem_feedback_complaint(NULL,NULL,'{message}','mail.test',ARRAY[]::text[],'mail.test','isp.test')
                """));

        Assert.Equal(6L, await Scalar("SELECT count(*) FROM email_recipient_suppressions WHERE complaint"));
        Assert.Equal(6L, await Scalar("SELECT count(*) FROM email_events WHERE type='email.complained'"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_sending_outcomes"));
        Assert.Equal(true, await Scalar("SELECT bool_and(paused_at IS NULL) FROM email_sending_controls"));
    }

    [Fact]
    public async Task A_database_of_schema_73_keeps_its_data_and_takes_no_complaint_until_the_operator_lists_a_provider()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 73);
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            var value = await command.ExecuteScalarAsync();
            return value is DBNull ? null : value;
        }
        var (tenant, administrator) = (Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Before');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{administrator}','before','unused',false,0);
            INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id)
                VALUES ('{tenant}','manual@example.org','{administrator}');
            INSERT INTO email_sending_outcomes(tenant_id,hour,sample,hard)
                VALUES ('{tenant}',date_bin('1 hour',clock_timestamp(),timestamptz '2000-01-01'),40,3);
            UPDATE email_sending_settings SET window_hours=12, version=5;
            UPDATE email_direct_settings SET bounce_host='mx.platform.test';
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(78, PostgresAdministratorStore.SchemaVersion);
        Assert.Equal(78, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.Equal(false, await Scalar("SELECT complaint FROM email_recipient_suppressions"));
        Assert.Equal("40:3:0", await Scalar("SELECT sample||':'||hard||':'||complaints FROM email_sending_outcomes"));
        Assert.Equal("12:5:168:5:3", await Scalar("""
            SELECT concat_ws(':', window_hours, version, complaint_window_hours, minimum_complaints, complaint_per_mille)
            FROM email_sending_settings
            """));
        Assert.Equal("mx.platform.test|0", await Scalar("""
            SELECT bounce_host || '|' || cardinality(providers) FROM rystem_feedback_complaint_policy()
            """));

        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration074", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetRawConstantValue()!;
        await Execute("UPDATE email_direct_settings SET feedback_providers=ARRAY['arf.mail.yahoo.com']");
        await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        Assert.Equal("arf.mail.yahoo.com", await Scalar("SELECT providers[1] FROM rystem_feedback_complaint_policy()"));
    }
}
