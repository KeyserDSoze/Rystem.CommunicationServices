using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>Schema 71 (013): a schema 70 database keeps its data, and only organizations with a subscription are held
/// to its state and counted, in the transaction that accepts their mail.</summary>
public sealed class MarketplaceSchemaTests : PostgresHostFixture
{
    private readonly Guid tenant = Guid.NewGuid(), domain = Guid.NewGuid(), sender = Guid.NewGuid();
    private NpgsqlConnection db = null!;

    private async Task<NpgsqlConnection> UpgradedAsync()
    {
        db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 70);
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{Guid.NewGuid()}','owner','kept-hash',false,3);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','s@mail.test');
            """);
        await SendAsync("before", "portal_test", "a@example.org");
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await new PostgresAdministratorStore(source).MigrateAsync();
        return db;
    }

    [Fact]
    public async Task Schema_70_keeps_its_data_and_71_can_be_applied_again()
    {
        await using var _ = await UpgradedAsync();

        Assert.Equal(71, PostgresAdministratorStore.SchemaVersion);
        Assert.Equal(71, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.Equal("owner:kept-hash:3", await Scalar("SELECT username||':'||password_hash||':'||version FROM administrators"));
        Assert.Equal("before", await Scalar("SELECT string_agg(idempotency_key,',') FROM email_outbox"));
        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration071", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetRawConstantValue()!;
        await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task An_organization_without_a_subscription_sends_as_before_and_is_not_counted()
    {
        await using var _ = await UpgradedAsync();

        await SendAsync("self", "portal_test", "a@example.org");

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_usage"));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("suspended")]
    [InlineData("unsubscribed")]
    public async Task Nothing_is_accepted_while_the_subscription_is_not_active(string state)
    {
        await using var _ = await UpgradedAsync();
        await SubscribeAsync(state);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => SendAsync("refused", "portal_test", "a@example.org"));

        Assert.Equal("RY403", refused.SqlState);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task Every_recipient_accepted_for_sending_is_counted_and_portal_tests_are_not()
    {
        await using var _ = await UpgradedAsync();
        await SubscribeAsync("active");

        await SendAsync("test", "portal_test", "a@example.org");
        await SendAsync("api", "api_key", "a@example.org", "b@example.org", "c@example.org");

        Assert.Equal("api:3", await Scalar("""
            SELECT string_agg(e.idempotency_key||':'||u.quantity, ',') FROM marketplace_usage u
            JOIN email_outbox e ON e.tenant_id=u.tenant_id AND e.id=u.message_id
            """));
    }

    private Task SubscribeAsync(string state) => Execute(
        $"INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{tenant}','{state}')");

    private async Task SendAsync(string key, string origin, params string[] recipients)
    {
        var (message, unit) = (Guid.NewGuid(), Guid.NewGuid());
        var keyId = origin == "api_key" ? $"'{await KeyAsync()}'" : "NULL";
        var list = string.Join(',', recipients.Select(x => $"'{x}'"));
        await Execute($"""
            INSERT INTO email_outbox(tenant_id,id,origin,key_id,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,subject,text_body)
                VALUES ('{tenant}','{message}','{origin}',{keyId},'{sender}','{domain}','s@mail.test','mail.test',0,0,0,'{key}',
                    decode(repeat('00',32),'hex'),1,ARRAY[{list}],'Subject','Body');
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ('{tenant}','{message}','{unit}',1,clock_timestamp()+interval '1 day');
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                SELECT '{tenant}','{message}',ordinal,'{unit}' FROM generate_series(1,{recipients.Length}) g(ordinal);
            """);
    }

    private async Task<Guid> KeyAsync()
    {
        var id = Guid.NewGuid();
        await Execute($"""
            INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at)
                VALUES ('{tenant}','{id}','k',decode(repeat('00',32),'hex'),clock_timestamp(),clock_timestamp()+interval '1 day')
            """);
        return id;
    }

    private async Task Execute(string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }
}
