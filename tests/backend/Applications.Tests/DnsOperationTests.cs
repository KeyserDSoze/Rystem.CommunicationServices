using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Preview, approval, apply and recovery (005-AC-08–11) over PostgreSQL with restricted roles.</summary>
public sealed class DnsOperationTests : DnsPersistenceFixture
{
    private const string Zone = "example.test", Name = "mail.example.test", Include = "spf.relay.test";
    private static readonly DnsRecordKey Ownership = new("_rystem-verification." + Name, DnsRecordType.Txt);
    private static readonly DnsRecordKey Spf = new(Name, DnsRecordType.Txt);
    private static readonly DnsRecordKey Dmarc = new("_dmarc." + Name, DnsRecordType.Txt);
    private static readonly string Proof = new('x', 84);

    private readonly string worker = "dnsw_" + Guid.NewGuid().ToString("N");
    private readonly InMemoryDnsZoneProvider zone = new(Zone, ["ns1.provider.test.", "ns2.provider.test."]);
    private readonly FakeZones zones = new();
    private readonly FakeNameServers lookup = new();
    private NpgsqlDataSource workerSource = null!;
    private PostgresDnsOperationQueue queue = null!;
    private DnsPlanService plans = null!;
    private DnsOperationService operations = null!;
    private DnsConnection connected = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        var password = Guid.NewGuid().ToString("N");
        await ExecuteAsync($"CREATE ROLE {worker} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS");
        await ExecuteAsync(Grants("rystem_dns_provisioning", worker));
        workerSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection)
            { SearchPath = schema, Username = worker, Password = password }.ConnectionString);
        await ExecuteAsync($"INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1)");
        zones.Zone = zone;
        var settings = new DnsProvisioningSettings(true, true);
        var recordSettings = new DnsRecordsSettings(new(Include), false, false);
        var policy = new DomainAdmissionPolicy(true);
        var connections = new PostgresDnsConnectionStore(database);
        var keys = new PostgresDkimKeyStore(database, policy);
        var records = new DnsRecordsService(new PostgresDomainDnsStore(database), keys,
            new PostgresTransportConfigurationStore(database), lookup, new NoDomainMailCapabilities(), policy, recordSettings,
            TimeProvider.System);
        var store = new PostgresDnsOperationStore(database);
        var opener = new DnsZoneOpener(zones, new PostgresDnsZoneGrantStore(source, database), settings);
        plans = new(records, connections, store, opener, lookup, keys, recordSettings, settings);
        queue = new(workerSource);
        operations = new(queue, zones, settings, policy);
        connected = NewConnection(tenant, Zone, DnsCredentialKind.ManagedIdentity);
        Assert.Equal(DomainStatus.Success, await connections.CreateAsync(Actor, new(connected, null), "dns-consent-v1", Ct));
        await ExecuteAsync($"INSERT INTO email_dns_zone_grants(tenant_id,zone_resource,zone_name,created_by) VALUES ('{tenant}','{connected.ZoneResource}','{Zone}','{admin}')");
    }

    public override async Task DisposeAsync()
    {
        if (workerSource is not null) await workerSource.DisposeAsync();
        await ExecuteAsync($"DROP OWNED BY {worker}; DROP ROLE {worker}");
        await base.DisposeAsync();
    }

    private async Task<DnsPlan> PreviewAsync()
    {
        var result = await plans.PreviewAsync(Actor, domain, connected.Id, Ct);
        Assert.Equal(DnsPlanOutcome.Success, result.Outcome);
        return result.Plan!;
    }

    private async Task<DnsOperation> ApplyAsync(DnsPlan plan, params Guid[] approved)
    {
        var result = await plans.ApplyAsync(Actor, domain, plan.Id, approved, Ct);
        Assert.Equal(DnsPlanOutcome.Success, result.Outcome);
        return result.Operation!;
    }

    private async Task<DnsOperation> OperationAsync() => Assert.Single((await plans.ListAsync(Actor, domain, Ct)).Operations!);

    private async Task<DnsOperation> RunAsync()
    {
        Assert.True(await operations.RunOnceAsync(Ct));
        return await OperationAsync();
    }

    private async Task<long> OwnedAsync() => (long)(await ScalarAsync("SELECT count(*) FROM email_dns_owned_values"))!;

    private static DnsPlannedChange At(DnsPlan plan, DnsRecordKey key) => Assert.Single(plan.Changes, x => x.Name == key.Name && x.Type == key.Type);

    [Fact]
    public async Task An_empty_zone_gets_exactly_the_listed_values_recorded_as_owned()
    {
        var plan = await PreviewAsync();
        Assert.Null(plan.Blocked);
        Assert.Equal([DnsChangeKind.Create, DnsChangeKind.Create, DnsChangeKind.Create], plan.Changes.Select(x => x.Kind));
        Assert.InRange(plan.ExpiresAt - plan.CreatedAt, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
        Assert.Empty(zone.Writes);
        var operation = await ApplyAsync(plan);
        Assert.Equal(DnsOperationState.Pending, operation.State);
        operation = await RunAsync();
        Assert.Equal(DnsOperationState.Applied, operation.State);
        Assert.All(operation.Results, x => Assert.Equal(DnsChangeState.Applied, x.State));
        Assert.Equal([Proof], zone.Values(Ownership));
        Assert.Equal(["v=spf1 include:" + Include + " ~all"], zone.Values(Spf));
        Assert.Equal(["v=DMARC1; p=none"], zone.Values(Dmarc));
        Assert.Equal(3, await OwnedAsync());
        Assert.False(await operations.RunOnceAsync(Ct));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_dns_audit WHERE action='plan.applied'"));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_dns_audit WHERE action='operation.completed'"));
        Assert.All((await PreviewAsync()).Changes, x => Assert.Equal(DnsChangeKind.Satisfied, x.Kind));
    }

    [Fact]
    public async Task An_existing_spf_is_changed_only_with_its_approval_and_unrelated_values_are_not_kept()
    {
        zone.Seed(Spf, 300, "v=spf1 include:other.test -all", "unrelated-verification=abc");
        var plan = await PreviewAsync();
        var spf = At(plan, Spf);
        Assert.Equal((DnsChangeKind.Replace, true), (spf.Kind, spf.RequiresApproval));
        Assert.Equal(["v=spf1 include:other.test -all"], spf.Current);
        Assert.DoesNotContain("unrelated-verification", (string)(await ScalarAsync("SELECT string_agg(row_to_json(p)::text,' ') FROM email_dns_plans p"))!);

        await ApplyAsync(plan);
        var operation = await RunAsync();
        Assert.Equal(DnsOperationState.Applied, operation.State);
        Assert.DoesNotContain(operation.Results, x => x.ChangeId == spf.Id);
        Assert.Equal(["v=spf1 include:other.test -all", "unrelated-verification=abc"], zone.Values(Spf));

        plan = await PreviewAsync();
        spf = At(plan, Spf);
        await ApplyAsync(plan, spf.Id);
        Assert.True(await operations.RunOnceAsync(Ct));
        Assert.Equal(["unrelated-verification=abc", "v=spf1 include:other.test include:" + Include + " -all"], zone.Values(Spf));
        var replaced = (await plans.ListAsync(Actor, domain, Ct)).Operations![0];
        Assert.Equal(["v=spf1 include:other.test -all"], Assert.Single(replaced.Results).Removed);
    }

    [Fact]
    public async Task An_alias_blocks_its_record_and_a_change_of_another_kind_cannot_be_approved()
    {
        zone.SeedUnmanaged(new(Name, DnsRecordType.Cname));
        var plan = await PreviewAsync();
        Assert.Equal(DnsChangeKind.Blocked, At(plan, Spf).Kind);
        Assert.Equal(DnsPlanOutcome.Invalid, (await plans.ApplyAsync(Actor, domain, plan.Id, [At(plan, Spf).Id], Ct)).Outcome);
        Assert.Empty(zone.Writes);
    }

    [Fact]
    public async Task A_record_set_that_changed_after_the_preview_is_not_written()
    {
        var plan = await PreviewAsync();
        await ApplyAsync(plan);
        zone.Seed(Dmarc, 300, "v=DMARC1; p=reject");
        var operation = await RunAsync();
        Assert.Equal(DnsOperationState.PartiallyApplied, operation.State);
        Assert.Equal(DnsChangeState.Conflict, operation.Results.Single(x => x.Name == Dmarc.Name).State);
        Assert.DoesNotContain(zone.Writes, x => x.Key == Dmarc);
        Assert.Equal(["v=DMARC1; p=reject"], zone.Values(Dmarc));
        Assert.Equal(2, await OwnedAsync());
    }

    [Fact]
    public async Task An_expired_plan_is_refused_and_a_plan_is_applied_once()
    {
        var plan = await PreviewAsync();
        await ExecuteAsync("UPDATE email_dns_plans SET expires_at = clock_timestamp() - interval '1 second'");
        Assert.Equal(DnsPlanOutcome.Expired, (await plans.ApplyAsync(Actor, domain, plan.Id, [], Ct)).Outcome);
        Assert.False(await operations.RunOnceAsync(Ct));

        plan = await PreviewAsync();
        var first = await ApplyAsync(plan);
        var second = await ApplyAsync(plan);
        Assert.Equal(first.Id, second.Id);
        await RunAsync();
        // Expiry no longer matters once it was submitted.
        await ExecuteAsync("UPDATE email_dns_plans SET expires_at = clock_timestamp() - interval '1 second'");
        Assert.Equal(first.Id, (await ApplyAsync(plan)).Id);
        Assert.False(await operations.RunOnceAsync(Ct));
        Assert.Equal(3, zone.Writes.Count);
    }

    [Fact]
    public async Task A_lost_answer_is_settled_by_reading_and_an_unreadable_zone_leaves_it_uncertain()
    {
        await ApplyAsync(await PreviewAsync());
        zone.Fail(ZoneFault.LostAnswerAfterWrite);
        Assert.Equal(DnsOperationState.Applied, (await RunAsync()).State);
        Assert.Equal(3, await OwnedAsync());

        zone.Recover();
        zone.Seed(Dmarc, 300);
        await ApplyAsync(await PreviewAsync());
        zones.AfterWrite = () => zone.Fail(ZoneFault.ServerError);
        Assert.True(await operations.RunOnceAsync(Ct));
        var latest = (await plans.ListAsync(Actor, domain, Ct)).Operations![0];
        Assert.Equal((DnsOperationState.Uncertain, DnsChangeState.Uncertain), (latest.State, Assert.Single(latest.Results).State));
        // Nothing unconfirmed becomes owned.
        Assert.Equal(3, await OwnedAsync());
    }

    [Theory]
    [InlineData(false, DnsOperationState.Failed, 0)]
    [InlineData(true, DnsOperationState.Applied, 3)]
    public async Task A_lease_left_by_a_stopped_worker_is_reconciled_and_never_replayed(bool written, DnsOperationState expected, long owned)
    {
        var plan = await PreviewAsync();
        await ApplyAsync(plan);
        var abandoned = (await queue.ClaimAsync(Ct))!;
        Assert.False(abandoned.Recovering);
        Assert.Null(await queue.ClaimAsync(Ct));
        if (written)
            foreach (var change in abandoned.Changes) zone.Seed(new(change.Name, change.Type), change.Ttl, [.. change.Add]);
        await ExecuteAsync("UPDATE email_dns_operations SET lease_until = clock_timestamp() - interval '1 second'");
        var operation = await RunAsync();
        Assert.Equal(expected, operation.State);
        Assert.Empty(zone.Writes);
        Assert.Equal(owned, await OwnedAsync());
        // The stopped worker cannot report any more.
        Assert.False(await queue.CompleteAsync(abandoned, DnsOperationState.Applied, [], Ct));
    }

    [Fact]
    public async Task Revoking_the_connection_cancels_what_is_pending()
    {
        await ApplyAsync(await PreviewAsync());
        Assert.Equal(DomainStatus.Success, await new PostgresDnsConnectionStore(database).RevokeAsync(Actor, connected.Id, Ct));
        Assert.Equal(DnsOperationState.Cancelled, (await OperationAsync()).State);
        Assert.False(await operations.RunOnceAsync(Ct));
        Assert.Empty(zone.Writes);
    }

    [Fact]
    public async Task Withdrawing_the_zone_or_disabling_the_domain_cancels_at_apply_time()
    {
        await ApplyAsync(await PreviewAsync());
        await ExecuteAsync("UPDATE email_dns_zone_grants SET revoked_at = clock_timestamp()");
        Assert.Equal(DnsOperationState.Cancelled, (await RunAsync()).State);
        Assert.Equal(DnsPlanOutcome.ZoneNotAssigned, (await plans.PreviewAsync(Actor, domain, connected.Id, Ct)).Outcome);
        Assert.Empty(zone.Writes);
    }

    [Theory]
    [InlineData("ns.elsewhere.test", DnsPlanBlock.NameServersMismatch)]
    [InlineData(null, DnsPlanBlock.NameServersUnverified)]
    public async Task A_zone_the_public_dns_does_not_use_cannot_be_written(string? nameServer, DnsPlanBlock expected)
    {
        lookup.NameServer = nameServer;
        var plan = await PreviewAsync();
        Assert.Equal(expected, plan.Blocked);
        Assert.Equal(DnsPlanOutcome.Blocked, (await plans.ApplyAsync(Actor, domain, plan.Id, [], Ct)).Outcome);
    }

    [Fact]
    public async Task A_delegated_name_cannot_be_written()
    {
        zone.Seed(new(Name, DnsRecordType.Ns), 300, "ns.elsewhere.test.");
        Assert.Equal(DnsPlanBlock.Delegated, (await PreviewAsync()).Blocked);
    }

    [Fact]
    public async Task Another_organization_sees_no_plan_or_operation()
    {
        var plan = await PreviewAsync();
        await ApplyAsync(plan);
        Assert.Equal(DnsPlanOutcome.NotFound, (await plans.ApplyAsync(Foreign, foreignDomain, plan.Id, [], Ct)).Outcome);
        Assert.Equal(DnsPlanOutcome.NotFound, (await plans.PreviewAsync(Foreign, domain, connected.Id, Ct)).Outcome);
        Assert.Equal(DnsPlanOutcome.NotFound, (await plans.ListAsync(Foreign, domain, Ct)).Outcome);
        foreach (var table in new[] { "email_dns_plans", "email_dns_operations", "email_dns_owned_values" })
            Assert.Equal(0L, await AsTenantAsync(foreignTenant, $"SELECT count(*) FROM {table}"));
    }

    [Theory]
    [InlineData("UPDATE email_dns_operations SET state='applied'", "42501")]
    [InlineData("UPDATE email_dns_operations SET results='[]'", "42501")]
    [InlineData("INSERT INTO email_dns_owned_values SELECT * FROM email_dns_owned_values", "42501")]
    [InlineData("DELETE FROM email_dns_owned_values", "42501")]
    [InlineData("UPDATE email_dns_plans SET expires_at=clock_timestamp()+interval '1 year'", "42501")]
    public async Task The_tenant_login_cannot_claim_an_outcome_or_ownership(string statement, string state)
    {
        await ApplyAsync(await PreviewAsync());
        var failure = await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(tenant, statement));
        Assert.Equal(state, failure.SqlState);
    }

    [Fact]
    public async Task The_worker_login_may_only_claim_and_complete()
    {
        await queue.ValidateAsync(source, database, Ct);
        await using var command = workerSource.CreateCommand("SELECT count(*) FROM email_dns_operations");
        var failure = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        await using var tooMuch = new PostgresDnsOperationQueueHolder(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tooMuch.Queue.ValidateAsync(source, database, Ct));
    }

    private sealed class PostgresDnsOperationQueueHolder(NpgsqlDataSource source) : IAsyncDisposable
    {
        public PostgresDnsOperationQueue Queue { get; } = new(source);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeNameServers : IDnsLookup
    {
        public string? NameServer = "NS1.provider.test";
        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct) => Task.FromResult(
            type == DnsRecordType.Ns && name == DnsOperationTests.Zone && NameServer is not null
                ? new DnsLookupResult(DnsLookupStatus.Ok, [new(NameServer, 3600)], name, false)
                : new DnsLookupResult(DnsLookupStatus.Unavailable, [], name, false));
    }

    private sealed class FakeZones : IDnsZoneProviderFactory
    {
        public InMemoryDnsZoneProvider Zone = null!;
        public Action? AfterWrite;
        public DnsZoneReference? Parse(DnsProviderKind provider, string? resource) => null;
        public IDnsZoneProvider Open(DnsZoneAccess access) => new Hooked(Zone, this);
        public IDnsZoneProvider Bound(IDnsZoneProvider zone, IReadOnlyCollection<string> domains,
            IReadOnlyCollection<DnsRecordType> writable) => new BoundedDnsZoneProvider(zone, domains, writable);

        private sealed class Hooked(IDnsZoneProvider inner, FakeZones owner) : IDnsZoneProvider
        {
            public string ZoneName => inner.ZoneName;
            public void Dispose() { }
            public Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct) => inner.CheckAccessAsync(ct);
            public Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct) => inner.ReadAsync(keys, ct);
            public async Task<DnsApplyResult> ApplyAsync(IReadOnlyList<DnsSetChange> changes, CancellationToken ct)
            {
                var result = await inner.ApplyAsync(changes, ct);
                owner.AfterWrite?.Invoke();
                return result;
            }
        }
    }
}
