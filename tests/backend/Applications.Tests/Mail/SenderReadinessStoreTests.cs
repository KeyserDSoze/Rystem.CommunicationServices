using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The DNS worker's side of sender readiness, which takes the organization lock before writing.</summary>
[Collection("DKIM signing")]
public sealed class SenderReadinessStoreTests : PostgresHostFixture
{
    private const string Worker = "rystem_dns_claim(), rystem_dns_complete(uuid,uuid,uuid,bigint,integer), "
        + "rystem_dns_dkim_claim(), rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), "
        + "rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[])";
    private static CancellationToken Ct => CancellationToken.None;

    private async Task<(DirectLab Direct, PostgresDnsRefreshStore Store, string Role)> LabAsync()
    {
        var direct = await DirectLab.CreateAsync(ScopedConnection, schema, checkedAddress: false);
        await direct.Lab.ExecuteAsync("DELETE FROM email_sender_readiness");
        var role = await direct.Lab.RoleAsync(Worker);
        var store = new PostgresDnsRefreshStore(role);
        await store.ValidateAsync(direct.Lab.Source, direct.Lab.Database, Ct);
        return (direct, store, new NpgsqlConnectionStringBuilder(role).Username!);
    }

    [Fact]
    public async Task Domains_of_organizations_allowed_to_send_directly_are_checked_when_due()
    {
        var (direct, store, _) = await LabAsync();
        await using var disposeDirect = direct;
        await using var disposeStore = store;

        var lease = await store.ClaimReadinessAsync(Ct);
        Assert.NotNull(lease);
        Assert.Equal(("mail.test", "mx.platform.test", "spf.platform.test", "bounce"),
            (lease.Domain, lease.Platform.BounceHost, lease.Platform.SpfInclude, lease.Platform.ReturnPathLabel));
        Assert.Null(await store.ClaimReadinessAsync(Ct));
        Assert.True(await store.CompleteReadinessAsync(lease, ["spf"], Ct));
        Assert.Equal("spf", await direct.Lab.ScalarAsync<string>("SELECT array_to_string(missing,',') FROM email_sender_readiness"));
        Assert.Null(await store.ClaimReadinessAsync(Ct));

        // Not ready yet: again after two minutes. A change of the platform settings: at once.
        await direct.Lab.ExecuteAsync("UPDATE email_sender_readiness SET next_check_at=clock_timestamp()");
        var again = await store.ClaimReadinessAsync(Ct);
        Assert.NotNull(again);
        Assert.False(await store.CompleteReadinessAsync(lease, [], Ct));
        Assert.True(await store.CompleteReadinessAsync(again, [], Ct));
        await direct.Lab.ExecuteAsync("UPDATE email_direct_settings SET checks_revision=checks_revision+1");
        Assert.NotNull(await store.ClaimReadinessAsync(Ct));

        await direct.Lab.ExecuteAsync("DELETE FROM email_sender_readiness; UPDATE email_transport_policies SET allow_direct=false");
        Assert.Null(await store.ClaimReadinessAsync(Ct));
    }

    [Fact]
    public async Task Saving_a_check_waits_for_a_portal_request_instead_of_deadlocking()
    {
        var (direct, store, role) = await LabAsync();
        await using var disposeDirect = direct;
        await using var disposeStore = store;
        var lease = (await store.ClaimReadinessAsync(Ct))!;
        await direct.Lab.ExecuteAsync("UPDATE email_sender_readiness SET checked_at=NULL");

        await using var portal = new NpgsqlConnection(direct.Lab.ScopedConnection);
        await portal.OpenAsync();
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, portal);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("BEGIN");
        await Execute($"SELECT id FROM tenants WHERE id='{direct.Lab.TenantId}' FOR UPDATE");
        var saving = store.CompleteReadinessAsync(lease, [], Ct);
        for (var attempt = 0; await direct.Lab.ScalarAsync<long>(
            $"SELECT count(*) FROM pg_stat_activity WHERE usename='{role}' AND wait_event_type='Lock'") == 0; attempt++)
        {
            Assert.True(attempt < 200, "The worker never waited for the organization.");
            await Task.Delay(50);
        }
        await Execute($"SELECT id FROM email_domains WHERE tenant_id='{direct.Lab.TenantId}' FOR UPDATE");
        await Execute("COMMIT");
        Assert.True(await saving);
    }
}
