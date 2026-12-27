using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class OutboxCapacityTests : PostgresHostFixture
{
    private const int Capacity = 10_000;
    private sealed record Tenant(Guid Id, Guid Key, Guid Sender, Guid Domain, string Name);

    [Fact]
    public async Task Finished_messages_do_not_use_tenant_capacity()
    {
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        var tenant = await SeedTenant(source, "mail.test");
        await Fill(source, tenant, "sent", 4_000);
        await Fill(source, tenant, "failed", 3_000);
        await Fill(source, tenant, "uncertain", 3_000);

        Assert.Equal(1, await Enqueue(source, tenant, "after-history"));
    }

    [Fact]
    public async Task Unfinished_messages_fill_the_capacity_of_their_tenant_only()
    {
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        var full = await SeedTenant(source, "mail.test");
        var other = await SeedTenant(source, "other.test");
        await Fill(source, full, "sent", 10);
        await Fill(source, full, "pending", Capacity - 3);
        await Fill(source, full, "leased", 1);
        await Fill(source, full, "handing_off", 1);

        Assert.Equal(1, await Enqueue(source, full, "last-free-slot"));
        Assert.Equal(5, await Enqueue(source, full, "one-too-many"));
        // The refusal consumes nothing and an accepted message can still be replayed.
        Assert.Equal(2, await Enqueue(source, full, "last-free-slot"));
        Assert.Equal(1, await Enqueue(source, other, "unaffected"));
        await Execute(source, $"""
            UPDATE email_outbox SET state='sent',completed_at=clock_timestamp()
                WHERE tenant_id='{full.Id}' AND idempotency_key='last-free-slot'
            """);
        Assert.Equal(1, await Enqueue(source, full, "one-too-many"));
    }

    [Fact]
    public async Task Upgrade_from_schema_40_frees_a_tenant_blocked_by_history()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 40);
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        var tenant = await SeedTenant(source, "mail.test");
        await Fill(source, tenant, "sent", Capacity);
        Assert.Equal(5, await Enqueue(source, tenant, "before-upgrade"));

        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(1, await Enqueue(source, tenant, "after-upgrade"));
        Assert.Equal(true, await Scalar(source, """
            SELECT count(*)=1 FROM pg_indexes WHERE schemaname=current_schema() AND indexname='email_outbox_unfinished'
            """));
        // An upgrade repair replays the migration over populated rows.
        await Execute(source, "DELETE FROM rystem_schema_migrations WHERE version>=41");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(1, await Enqueue(source, tenant, "after-repair"));
        Assert.Equal((long)Capacity + 2, await Scalar(source, $"SELECT count(*) FROM email_outbox WHERE tenant_id='{tenant.Id}'"));
    }

    private static async Task<Tenant> SeedTenant(NpgsqlDataSource source, string domainName)
    {
        var tenant = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var domain = Guid.NewGuid();
        var sender = Guid.NewGuid();
        await Execute(source, $"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic {domainName}');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','capacity','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','{domainName}',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@{domainName}');
            """);
        // Schemas before 47 have no selection; the upgrade selects the platform relay for existing organizations.
        if (await Scalar(source, "SELECT to_regclass('email_transport_configurations') IS NOT NULL") is true)
            await Execute(source, $"INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1)");
        // These tests fill the queue far beyond what an organization may send (015).
        if (await Scalar(source, "SELECT to_regclass('email_sending_controls') IS NOT NULL") is true)
            await Execute(source, $"UPDATE email_sending_controls SET per_hour=1000000, per_day=10000000 WHERE tenant_id='{tenant}'");
        await using var db = await source.OpenConnectionAsync();
        var key = await OlderSchema.IssueKeyAsync(db, tenant, admin, sender);
        return new(tenant, key.Id, sender, domain, domainName);
    }

    private static Task Fill(NpgsqlDataSource source, Tenant tenant, string state, int count) => Execute(source, $"""
        INSERT INTO email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,tenant_version,
            sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body,state,attempt_count,
            lease_id,lease_until,completed_at,failure_code)
        SELECT '{tenant.Id}',gen_random_uuid(),'{tenant.Key}','{tenant.Sender}','{tenant.Domain}','sender@{tenant.Name}',
            '{tenant.Name}',0,0,0,'{state}-'||n,sha256(convert_to('{state}-'||n,'UTF8')),ARRAY['first@example.org'],
            'Subject','Body','{state}',{(state == "pending" ? 0 : 1)},
            {(state is "leased" or "handing_off" ? "gen_random_uuid(),clock_timestamp()+interval '1 hour'" : "NULL,NULL")},
            {(state is "sent" or "failed" or "uncertain" ? "clock_timestamp()" : "NULL")},
            {(state == "failed" ? "'permanent_failure'" : state == "uncertain" ? "'handoff_unknown'" : "NULL")}
        FROM generate_series(1,{count}) n
        """);

    private static async Task<int> Enqueue(NpgsqlDataSource source, Tenant tenant, string idempotencyKey)
    {
        var submission = EmailSubmission.TryCreate(tenant.Sender, "sender@" + tenant.Name, ["first@example.org"],
            "Subject", "Body", idempotencyKey)!;
        await using var command = source.CreateCommand("""
            SELECT status FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,@address,@name,
                0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,@idempotency,@fingerprint,
                ARRAY['first@example.org'],'Subject','Body',NULL::text,1,NULL,NULL,NULL)
            """);
        command.Parameters.AddWithValue("tenant", tenant.Id);
        command.Parameters.AddWithValue("key", tenant.Key);
        command.Parameters.AddWithValue("sender", tenant.Sender);
        command.Parameters.AddWithValue("domain", tenant.Domain);
        command.Parameters.AddWithValue("address", "sender@" + tenant.Name);
        command.Parameters.AddWithValue("name", tenant.Name);
        command.Parameters.AddWithValue("idempotency", idempotencyKey);
        command.Parameters.AddWithValue("fingerprint", submission.CopyFingerprint());
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task Execute(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> Scalar(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }
}
