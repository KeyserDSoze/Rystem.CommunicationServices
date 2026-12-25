using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>
/// The portal locks an organization and then its domain. A worker saving an outcome must take them in the same order,
/// or a status read that meets it ends in a deadlock.
/// </summary>
public sealed class DnsWorkerLockOrderTests : DnsApplyFixture
{
    [Fact]
    public async Task Saving_an_applied_operation_waits_for_a_portal_request_instead_of_deadlocking()
    {
        await ApplyAsync(await PreviewAsync());
        await using var portal = await PortalAsync();
        zones.AfterWrite = () => Execute(portal, $"SELECT id FROM tenants WHERE id='{tenant}' FOR UPDATE");

        var saving = operations.RunOnceAsync(Ct);
        await LockDomainOnceTheWorkerWaitsAsync(portal);

        Assert.True(await saving);
        Assert.Equal(DnsOperationState.Applied, (await OperationAsync()).State);
    }

    [Fact]
    public async Task Saving_a_comparison_waits_for_a_portal_request_instead_of_deadlocking()
    {
        await PublishAsync();
        // The first pass schedules what was published; the second holds the claim.
        await queue.ClaimDriftAsync(Ct);
        await ExecuteAsync("UPDATE email_dns_drift_checks SET next_at = clock_timestamp() - interval '1 second', lease_until = NULL");
        var claim = (await queue.ClaimDriftAsync(Ct))!;
        var missing = claim.Published.Where(x => x.Name == Dmarc.Name)
            .Select(x => new DnsDriftObservation(x.Name, x.Type, DnsDrift.Compare(x.Name, x.Type, [x.Value], [], null))).ToArray();
        await using var portal = await PortalAsync();
        Execute(portal, $"SELECT id FROM tenants WHERE id='{tenant}' FOR UPDATE");

        var saving = queue.CompleteDriftAsync(claim, DnsProviderStatus.Success, missing, Ct);
        await LockDomainOnceTheWorkerWaitsAsync(portal);

        Assert.True(await saving);
    }

    private async Task<NpgsqlConnection> PortalAsync()
    {
        var portal = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString);
        await portal.OpenAsync();
        Execute(portal, "BEGIN");
        return portal;
    }

    private static void Execute(NpgsqlConnection portal, string sql)
    {
        using var command = new NpgsqlCommand(sql, portal);
        command.ExecuteNonQuery();
    }

    private async Task LockDomainOnceTheWorkerWaitsAsync(NpgsqlConnection portal)
    {
        for (var attempt = 0; (long)(await ScalarAsync(
            $"SELECT count(*) FROM pg_stat_activity WHERE usename='{worker}' AND wait_event_type='Lock'"))! == 0; attempt++)
        {
            Assert.True(attempt < 200, "The worker never waited for the organization.");
            await Task.Delay(50);
        }
        Execute(portal, $"SELECT id FROM email_domains WHERE tenant_id='{tenant}' AND id='{domain}' FOR UPDATE");
        Execute(portal, "COMMIT");
    }
}
