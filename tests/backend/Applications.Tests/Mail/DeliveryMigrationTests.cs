using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Messages of schema 47 become one platform relay unit each, with their outcome preserved.</summary>
public sealed class DeliveryMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Upgrade_gives_every_message_one_unit_and_keeps_its_outcome()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 47);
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
        var (tenant, admin, domain, sender, key) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','upgrade','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@mail.test');
            INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at)
                VALUES ('{tenant}','{key}','Upgrade',sha256('x'::bytea),clock_timestamp(),clock_timestamp()+interval '1 day');
            """);
        var token = Guid.NewGuid();
        async Task Row(string name, string state, int attempts, string extra = "", string values = "") => await Execute($"""
            INSERT INTO email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body,state,attempt_count{extra})
            VALUES ('{tenant}',gen_random_uuid(),'{key}','{sender}','{domain}','sender@mail.test','mail.test',0,0,0,
                '{name}',sha256(convert_to('{name}','UTF8')),ARRAY['first@example.org','second@example.net'],'Subject','Body',
                '{state}',{attempts}{values})
            """);
        await Row("pending", "pending", 2);
        await Row("leased", "leased", 1, ",lease_id,lease_until", ",gen_random_uuid(),clock_timestamp()+interval '1 minute'");
        await Row("handing", "handing_off", 1, ",lease_id,lease_until,feedback_token",
            ",gen_random_uuid(),clock_timestamp()+interval '1 minute',gen_random_uuid()");
        await Row("sent", "sent", 1, ",completed_at,feedback_token", $",clock_timestamp(),'{token}'");
        await Row("failed", "failed", 5, ",completed_at,failure_code", ",clock_timestamp(),'retry_exhausted'");
        await Row("uncertain", "uncertain", 1, ",completed_at,failure_code", ",clock_timestamp(),'handoff_unknown'");
        await Row("purged", "sent", 1, ",completed_at", ",clock_timestamp()");
        await Execute("UPDATE email_outbox SET recipients=NULL,subject=NULL,text_body=NULL,payload_purged_at=clock_timestamp() WHERE idempotency_key='purged'");

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        const string summary = """
            SELECT string_agg(concat_ws(':',e.idempotency_key,e.state,e.failure_code,d.kind,d.state,d.attempts,
                (SELECT string_agg(DISTINCT r.state,'/') FROM email_outbox_recipients r WHERE r.message_id=e.id)),
                ' ' ORDER BY e.idempotency_key)
            FROM email_outbox e JOIN email_outbox_deliveries d ON d.tenant_id=e.tenant_id AND d.message_id=e.id
            """;
        const string expected = "failed:failed:retry_exhausted:1:failed:5:failed handing:uncertain:handoff_unknown:1:uncertain:1:uncertain "
            + "leased:pending:1:pending:1:pending pending:pending:1:pending:2:pending purged:sent:1:accepted:1 "
            + "sent:sent:1:accepted:1:accepted uncertain:uncertain:handoff_unknown:1:uncertain:1:uncertain";
        Assert.Equal(expected, await Text(summary));
        Assert.Equal(token.ToString(), await Text("SELECT return_path_token::text FROM email_outbox_deliveries d JOIN email_outbox e ON e.id=d.message_id WHERE e.idempotency_key='sent'"));
        // Queued mail keeps at least a day to be delivered.
        Assert.Equal("true", await Text("SELECT bool_and(expires_at>clock_timestamp()+interval '23 hours')::text FROM email_outbox_deliveries WHERE state='pending'"));

        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=48");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(expected, await Text(summary));
    }
}
