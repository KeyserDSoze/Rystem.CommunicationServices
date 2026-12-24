using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Records changed outside the portal are reported once per transition and never repaired (005-AC-13).</summary>
public sealed class DnsDriftTests : DnsApplyFixture
{
    private DnsDriftService Drift => new(queue, zones, lookup, Settings);
    private PostgresDnsOperationStore Store => new(database);

    private async Task PublishedAsync()
    {
        await PublishAsync();
        await DueAsync();
    }

    // Brings the next comparison forward.
    private Task DueAsync() => ExecuteAsync("""
        DO $$ BEGIN
            IF to_regclass('email_dns_drift_checks') IS NOT NULL THEN
                UPDATE email_dns_drift_checks SET next_at = clock_timestamp() - interval '1 second', lease_until = NULL;
            ELSE NULL; END IF;
        END $$
        """);

    private async Task CheckAsync()
    {
        await DueAsync();
        // The first pass only schedules what was published since the last one.
        if (!await Drift.RunOnceAsync(Ct)) { await DueAsync(); Assert.True(await Drift.RunOnceAsync(Ct)); }
    }

    private async Task<DnsDriftReport> ReportAsync()
    {
        var (status, report) = await Store.ReadDriftAsync(Actor, domain, Ct);
        Assert.Equal(DomainStatus.Success, status);
        return report!;
    }

    private async Task<long> EventsAsync(string action) =>
        (long)(await ScalarAsync($"SELECT count(*) FROM email_dns_audit WHERE action='{action}'"))!;

    [Fact]
    public async Task A_record_removed_outside_is_reported_once_and_not_repaired()
    {
        await PublishedAsync();
        await CheckAsync();
        Assert.Empty((await ReportAsync()).Findings);
        var writes = zone.Writes.Count;
        zone.Seed(Dmarc, 300);

        await CheckAsync();
        await CheckAsync();
        var finding = Assert.Single((await ReportAsync()).Findings);
        Assert.Equal((Dmarc.Name, DnsRecordType.Txt, DnsDriftState.Missing), (finding.Name, finding.Type, finding.State));
        Assert.Empty(finding.Observed);
        Assert.Equal(1, await EventsAsync("drift.detected"));
        Assert.Equal(writes, zone.Writes.Count);
        Assert.Null(zone.Values(Dmarc));
        Assert.False(await operations.RunOnceAsync(Ct));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_dns_plans"));
    }

    [Fact]
    public async Task A_changed_record_is_reported_with_its_value_until_it_is_put_back()
    {
        zone.Seed(Spf, 300, "unrelated-verification=abc");
        await PublishedAsync();
        var published = zone.Values(Spf)!.ToArray();
        zone.Seed(Spf, 300, "unrelated-verification=abc", "another-unrelated=1", published[1]);
        await CheckAsync();
        Assert.Empty((await ReportAsync()).Findings);

        zone.Seed(Spf, 300, published[1], "v=spf1 a -all");
        await CheckAsync();
        var finding = Assert.Single((await ReportAsync()).Findings);
        Assert.Equal(DnsDriftState.Changed, finding.State);
        Assert.Equal([published[1], "v=spf1 a -all"], finding.Observed);

        zone.Seed(Spf, 300, published);
        await CheckAsync();
        Assert.Empty((await ReportAsync()).Findings);
        Assert.Equal((1L, 1L), (await EventsAsync("drift.detected"), await EventsAsync("drift.resolved")));
    }

    [Fact]
    public async Task A_record_public_dns_does_not_answer_is_reported_and_an_unreachable_resolver_changes_nothing()
    {
        await PublishedAsync();
        lookup.Public[Dmarc.Name] = [];
        await CheckAsync();
        Assert.Equal(DnsDriftState.NotPublished, Assert.Single((await ReportAsync()).Findings).State);
        lookup.Public[Dmarc.Name] = null;
        await CheckAsync();
        Assert.Equal(DnsDriftState.NotPublished, Assert.Single((await ReportAsync()).Findings).State);
        lookup.Public.Clear();
        await CheckAsync();
        Assert.Empty((await ReportAsync()).Findings);
    }

    [Fact]
    public async Task A_zone_that_cannot_be_read_is_said_and_keeps_what_was_known()
    {
        await PublishedAsync();
        zone.Seed(Dmarc, 300);
        await CheckAsync();
        zone.Fail(ZoneFault.Unauthorized);
        await CheckAsync();
        var report = await ReportAsync();
        Assert.Equal(DnsProviderStatus.Unauthorized, report.Failure);
        Assert.NotNull(report.CheckedAt);
        Assert.Equal(DnsDriftState.Missing, Assert.Single(report.Findings).State);
    }

    [Fact]
    public async Task Comparisons_run_on_a_schedule_and_within_the_organizations_budget()
    {
        await PublishAsync();
        var reads = zone.Reads.Count;
        // Nothing is compared right after publishing: DNS needs time.
        Assert.False(await Drift.RunOnceAsync(Ct));
        Assert.Equal(reads, zone.Reads.Count);
        await CheckAsync();
        reads = zone.Reads.Count;
        Assert.False(await Drift.RunOnceAsync(Ct));
        Assert.InRange((double)(decimal)(await ScalarAsync(
            "SELECT extract(epoch FROM next_at - clock_timestamp()) FROM email_dns_drift_checks"))!, 5.9 * 3600, 6 * 3600);

        await ExecuteAsync($"UPDATE email_dns_provider_budget SET calls={PostgresDnsConnectionStore.ProviderCallsPerMinute}, started_at=clock_timestamp()");
        await DueAsync();
        Assert.False(await Drift.RunOnceAsync(Ct));
        Assert.Equal(reads, zone.Reads.Count);
    }

    [Fact]
    public async Task A_disabled_domain_or_a_revoked_connection_is_not_compared()
    {
        await PublishedAsync();
        await CheckAsync();
        var reads = zone.Reads.Count;
        await ExecuteAsync("UPDATE email_domains SET enabled=false, verified_until=NULL");
        await DueAsync();
        Assert.False(await Drift.RunOnceAsync(Ct));
        await ExecuteAsync("UPDATE email_domains SET enabled=true");
        await new PostgresDnsConnectionStore(database).RevokeAsync(Actor, connected.Id, Ct);
        await DueAsync();
        Assert.False(await Drift.RunOnceAsync(Ct));
        Assert.Equal(reads, zone.Reads.Count);
    }

    [Fact]
    public async Task Publishing_again_or_undoing_clears_the_warning_at_once()
    {
        await PublishedAsync();
        zone.Seed(Dmarc, 300);
        await CheckAsync();
        Assert.Single((await ReportAsync()).Findings);
        await ExecuteAsync("UPDATE email_dns_operations SET created_at=created_at-interval '1 minute'");
        var published = await PublishAsync();
        Assert.Empty((await ReportAsync()).Findings);
        await ApplyAsync(await UndoAsync(published.Id));
        Assert.True(await operations.RunOnceAsync(Ct));
        Assert.Empty((await ReportAsync()).Findings);
    }

    [Fact]
    public async Task Another_organization_sees_nothing_and_the_tenant_login_cannot_hide_a_finding()
    {
        await PublishedAsync();
        zone.Seed(Dmarc, 300);
        await CheckAsync();
        Assert.Equal(DomainStatus.NotFound, (await Store.ReadDriftAsync(Foreign, domain, Ct)).Status);
        foreach (var table in new[] { "email_dns_observations", "email_dns_drift_checks" })
        {
            Assert.Equal(0L, await AsTenantAsync(foreignTenant, $"SELECT count(*) FROM {table}"));
            foreach (var statement in new[] { $"DELETE FROM {table}", $"UPDATE {table} SET tenant_id=tenant_id" })
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(tenant, statement))).SqlState);
        }
        await queue.ValidateAsync(source, database, Ct);
    }
}
