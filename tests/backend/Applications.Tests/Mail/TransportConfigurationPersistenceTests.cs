using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class TransportConfigurationPersistenceTests : TransportFixture
{
    [Fact]
    public async Task The_upgrade_selects_the_platform_relay_for_existing_organizations_only()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 46);
        await ExecuteAsync("INSERT INTO tenants(id,name) VALUES ('11111111-1111-1111-1111-111111111111','Existing')");
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        var store = new PostgresAdministratorStore(source);
        await store.MigrateAsync();
        Assert.Equal((short)1, await ScalarAsync("SELECT selected_kind FROM email_transport_configurations WHERE tenant_id='11111111-1111-1111-1111-111111111111'"));

        await ExecuteAsync("INSERT INTO tenants(id,name) VALUES ('22222222-2222-2222-2222-222222222222','Newer')");
        await ExecuteAsync("DELETE FROM rystem_schema_migrations WHERE version>=47");
        await store.MigrateAsync();
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_transport_configurations"));
        Assert.Equal((long)PostgresAdministratorStore.SchemaVersion, Convert.ToInt64(await ScalarAsync("SELECT max(version) FROM rystem_schema_migrations")));
    }

    [Fact]
    public async Task Selection_is_read_per_organization_with_its_revisions()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (first, one) = await TenantAsync(host, platform, "Tenant one");
        var (second, two) = await TenantAsync(host, platform, "Tenant two");
        using var _ = one;
        using var __ = two;
        var selector = host.Services.GetRequiredService<ITransportSelector>();
        Assert.Equal(TransportSelectionStatus.NotConfigured, (await selector.SelectAsync(first, default)).Status);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(one, Transport, Choice("tenant_relay", Relay(), retryWindowHours: 12))).Status);
        var chosen = await selector.SelectAsync(first, default);
        Assert.Equal(TransportSelectionStatus.Selected, chosen.Status);
        Assert.Equal((first, TransportKind.TenantRelay, 1L, 0L, TimeSpan.FromHours(12), ReturnPathMode.Sender),
            (chosen.Selection!.TenantId, chosen.Selection.Kind, chosen.Selection.ConfigurationRevision,
                chosen.Selection.PolicyRevision, chosen.Selection.RetryWindow, chosen.Selection.ReturnPathMode));
        Assert.Equal(TransportSelectionStatus.NotConfigured, (await selector.SelectAsync(second, default)).Status);

        // A kind recorded on a message is revalidated as itself, never replaced.
        Assert.Equal(TransportKind.PlatformRelay, (await selector.ResolveAsync(first, TransportKind.PlatformRelay, default)).Selection!.Kind);
        Assert.Equal(TransportSelectionStatus.NotConfigured, (await selector.ResolveAsync(second, TransportKind.TenantRelay, default)).Status);
        Assert.Equal(TransportSelectionStatus.NotAllowed, (await selector.ResolveAsync(first, TransportKind.Direct, default)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, $"{Delivery}/organizations/{first}",
            new { allowed = new[] { "platform_relay" }, expectedRevision = 0 })).Status);
        var withdrawn = await selector.SelectAsync(first, default);
        Assert.Equal((TransportSelectionStatus.NotAllowed, null), (withdrawn.Status, withdrawn.Selection));
    }

    [Fact]
    public async Task Stored_settings_are_reachable_only_through_the_scoped_functions()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (first, one) = await TenantAsync(host, platform, "Tenant one");
        var (second, two) = await TenantAsync(host, platform, "Tenant two");
        using var _ = one;
        using var __ = two;
        var actor = (string)(await ScalarAsync($"SELECT id || ',' || version FROM administrators WHERE tenant_id='{first}'"))!;
        var (admin, version) = (actor.Split(',')[0], actor.Split(',')[1]);
        async Task<long> Rows(Guid scope, Guid tenant, string currentVersion) => (long)(await ScalarAsync(
            $"SELECT set_config('rystem.tenant_id','{scope}',false); SELECT count(*) FROM rystem_transport_read('{tenant}','{admin}',{currentVersion})", last: true))!;
        Assert.Equal(1L, await Rows(first, first, version));
        Assert.Equal(0L, await Rows(second, first, version));
        Assert.Equal(0L, await Rows(first, first, version + "0"));
        Assert.Equal(0L, await Rows(second, second, version));
        foreach (var table in new[] { "email_transport_policies", "email_transport_configurations", "email_platform_relay", "email_transport_audit" })
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM information_schema.table_privileges WHERE table_schema='{schema}' AND table_name='{table}' AND grantee='PUBLIC'"));
        Assert.Equal(0L, await ScalarAsync($"""
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='{schema}' AND (p.proname LIKE 'rystem\_transport\_%' OR p.proname LIKE 'rystem\_platform\_%')
                AND (p.proacl IS NULL OR EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee=0))
            """));
    }

    private async Task<object?> ScalarAsync(string sql, bool last)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await using var reader = await command.ExecuteReaderAsync();
        if (last) await reader.NextResultAsync();
        return await reader.ReadAsync() ? reader.GetValue(0) : null;
    }
}
