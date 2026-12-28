using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Limits;

/// <summary>Sending limits, the pause and late usage (schema 73), on a new database and on one with mail and a
/// stopped subscription (015-AC-07).</summary>
public sealed class SendingSchemaTests : PostgresHostFixture
{
    [Fact]
    public async Task A_database_of_schema_72_keeps_its_organizations_at_the_standard_level_and_can_be_migrated_again()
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
        var (tenant, domain, sender, message, unit) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (bought, stopped) = (Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Before'),('{bought}','Bought'),('{stopped}','Stopped');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','s@mail.test');
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,subject,text_body)
                VALUES ('{tenant}','{message}','portal_test','{sender}','{domain}','s@mail.test','mail.test',0,0,0,'queued',
                    decode(repeat('00',32),'hex'),1,ARRAY['a@example.org'],'Kept','Body');
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ('{tenant}','{message}','{unit}',1,clock_timestamp()+interval '1 day');
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                VALUES ('{tenant}','{message}',1,'{unit}');
            INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state,state_at)
                VALUES ('sub-active','{bought}','active',clock_timestamp()-interval '2 days'),
                    ('sub-gone','{stopped}','unsubscribed',clock_timestamp()-interval '2 days');
            INSERT INTO marketplace_usage_batches(id,tenant_id,subscription_id,meter,tag_code,quantity,occurred_at,due_at)
                VALUES (gen_random_uuid(),'{stopped}','sub-gone','email','email_sent',3,clock_timestamp()-interval '2 days',
                    clock_timestamp()+interval '1 day');
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(79, PostgresAdministratorStore.SchemaVersion);
        Assert.Equal(79, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.NotNull(await Scalar("SELECT to_regclass('email_sending_controls')::text"));
        Assert.Equal("Before:t,Bought:t,Stopped:t", await Levels());
        // A stopped subscription knows since when, and what it had not reported is offered again under the new rules.
        Assert.Equal(true, await Scalar("""
            SELECT stopped_at = state_at FROM marketplace_subscriptions WHERE subscription_id='sub-gone'
            """));
        Assert.Equal(true, await Scalar("""
            SELECT stopped_at IS NULL FROM marketplace_subscriptions WHERE subscription_id='sub-active'
            """));
        Assert.Equal(true, await Scalar("SELECT due_at <= clock_timestamp() FROM marketplace_usage_batches"));

        var later = Guid.NewGuid();
        await Execute($"INSERT INTO tenants(id,name) VALUES ('{later}','Later')");
        await Execute("UPDATE email_sending_settings SET starting_per_hour=7, version=3");
        foreach (var name in new[] { "073", "073LateUsage", "074", "075", "079" })
        {
            var sql = (string)typeof(PostgresAdministratorStore).Assembly
                .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration" + name, true)!
                .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .GetRawConstantValue()!;
            await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        }

        Assert.Equal("Before:t,Bought:t,Later:f,Stopped:t", await Levels());
        Assert.Equal("7:3", await Scalar("SELECT starting_per_hour||':'||version FROM email_sending_settings"));
        // Mail queued before the upgrade is still delivered.
        Assert.Equal(message, await Scalar("SELECT message_id FROM rystem_delivery_claim(ARRAY[1])"));

        async Task<object?> Levels() => await Scalar("""
            SELECT string_agg(t.name||':'||c.standard::text::char,',' ORDER BY t.name)
            FROM email_sending_controls c JOIN tenants t ON t.id=c.tenant_id
            """);
    }

    // The smallest Azure PostgreSQL allows 50 connections with 64 locks each (3200), and a new database is migrated
    // in one transaction while nothing else runs yet. A quarter is kept free. PostgreSQL 17.11 takes about 470 more
    // entries than 17.10 for the same schema.
    [Fact]
    public async Task A_new_database_is_migrated_within_the_lock_table_of_the_smallest_server()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await BuildSchemaAsync(db, PostgresAdministratorStore.SchemaVersion);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE pid=pg_backend_pid() AND NOT fastpath AND locktype<>'virtualxid'", db);
        var held = (long)(await command.ExecuteScalarAsync())!;
        await using var all = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE pid=pg_backend_pid()", db);
        var total = (long)(await all.ExecuteScalarAsync())!;

        Assert.Equal(79, PostgresAdministratorStore.SchemaVersion);
        Assert.InRange(total, held, 2400);
    }
}
