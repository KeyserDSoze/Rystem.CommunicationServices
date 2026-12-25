using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A schema 64 database with queued and sent mail reaches the current schema, keeps everything it had and
/// records events only for what happens from then on.</summary>
public sealed class EventMigrationTests : PostgresHostFixture
{
    [Fact]
    public async Task Mail_of_schema_64_survives_and_only_later_changes_make_events()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 64);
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
        var (tenant, domain, sender) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (queued, sent) = (Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','s@mail.test');
            """);
        foreach (var (message, key, state, unitState) in new[] { (queued, "queued", "pending", "pending"), (sent, "sent", "sent", "accepted") })
        {
            var unit = Guid.NewGuid();
            var done = state == "sent" ? "clock_timestamp()" : "NULL";
            await Execute($"""
                INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                    sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,subject,text_body,
                    state,completed_at)
                    VALUES ('{tenant}','{message}','portal_test','{sender}','{domain}','s@mail.test','mail.test',0,0,0,'{key}',
                        decode(repeat('00',32),'hex'),1,ARRAY['a@example.org'],'Kept','Body','{state}',{done});
                INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,state,expires_at,completed_at)
                    VALUES ('{tenant}','{message}','{unit}',1,'{unitState}',clock_timestamp()+interval '1 day',{done});
                INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id,state)
                    VALUES ('{tenant}','{message}',1,'{unit}','{unitState}');
                """);
        }

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(PostgresAdministratorStore.SchemaVersion, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.Equal("queued:pending,sent:sent", await Scalar(
            "SELECT string_agg(idempotency_key||':'||state,',' ORDER BY idempotency_key) FROM email_outbox"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_events"));
        // The migrations since 64 can be applied again.
        foreach (var name in new[] { "065", "066", "067", "068" })
        {
            var type = typeof(PostgresAdministratorStore).Assembly.GetTypes()
                .Single(x => x.Name.StartsWith("AdministrationMigration" + name, StringComparison.Ordinal));
            var sql = (string)type.GetField("Sql", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        }
        // Old mail still claims, and what happens to it now is recorded.
        Assert.Equal(queued, await Scalar("SELECT message_id FROM rystem_delivery_claim(ARRAY[1])"));
        await Execute($"UPDATE email_outbox_recipients SET state='accepted' WHERE message_id='{queued}'");
        await Execute($"SELECT rystem_api_key_bounce_record('{tenant}','{sent}','a@example.org',1)");
        Assert.Equal("email.deferred:1,email.relayed:1", await Scalar(
            "SELECT string_agg(type||':'||sequence,',' ORDER BY type) FROM email_events"));
    }
}
