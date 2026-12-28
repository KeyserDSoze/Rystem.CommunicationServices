using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Services;

/// <summary>Schema 72 (014-AC-01): a schema 71 database keeps its data and behaviour, all of it in a first service.</summary>
public sealed class ServiceSchemaTests : ServiceSchemaFixture
{
    private static readonly string[] Owned =
    [
        "email_domains", "email_senders", "email_sender_groups", "email_sender_group_members", "email_api_keys",
        "email_api_key_grants", "email_templates", "email_template_senders", "email_template_keys", "email_outbox",
        "marketplace_usage", "mail_mailboxes", "mail_aliases", "mail_alias_targets", "mail_addresses", "mail_inbound_domains"
    ];

    [Fact]
    public async Task An_upgrade_puts_everything_in_a_first_service_and_changes_nothing_else()
    {
        await using var _ = await OpenAsync();
        await BuildSchemaAsync(db, 71);
        await SeedAsync();
        var message = await SendAsync("before", sender);
        var epochs = await Scalar("SELECT string_agg(name||authorization_version::text, ',' ORDER BY name) FROM email_domains");
        Assert.Equal(true, await Scalar($"SELECT rystem_outbox_send_current('{tenant}','{message}')"));

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        Assert.Equal(79, PostgresAdministratorStore.SchemaVersion);
        Assert.Equal(79, await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
        Assert.Equal("Acme:true,Idle:true", await Scalar("""
            SELECT string_agg(s.name||':'||s.is_default, ',' ORDER BY s.name) FROM organization_services s
            """));
        var first = await Scalar($"SELECT id FROM organization_services WHERE tenant_id='{tenant}'");
        foreach (var table in Owned)
            Assert.Equal((table, 0L, false), (table,
                (long)(await Scalar($"SELECT count(*) FROM {table} WHERE service_id IS DISTINCT FROM '{first}'"))!,
                (long)(await Scalar($"SELECT count(*) FROM {table}"))! == 0));
        // Queued mail is still allowed out, and nothing a message depends on moved.
        Assert.Equal(true, await Scalar($"SELECT rystem_outbox_send_current('{tenant}','{message}')"));
        Assert.Equal(epochs,
            await Scalar("SELECT string_agg(name||authorization_version::text, ',' ORDER BY name) FROM email_domains"));
        await SendAsync("after", sender);

        // The script can be applied again, as after a restore of the version table.
        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=72");
        await new PostgresAdministratorStore(source).MigrateAsync();
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM organization_services"));
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task An_organization_is_born_with_a_first_service_however_it_is_created()
    {
        await using var _ = await OpenAsync();
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();

        await Execute($"INSERT INTO tenants(id,name) VALUES ('{tenant}','  Società Ünited  ' || repeat('x',200))");

        Assert.Equal(("Società Ünited  " + new string('x', 200))[..80],
            await Scalar($"SELECT name FROM organization_services WHERE tenant_id='{tenant}' AND is_default"));
    }
}
