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

/// <summary>A verified domain, a connected zone held in memory and the provisioning worker on its restricted login.</summary>
public abstract class DnsApplyFixture : DnsPersistenceFixture
{
    protected const string Zone = "example.test", Name = "mail.example.test", Include = "spf.relay.test";
    protected static readonly DnsRecordKey Ownership = new("_rystem-verification." + Name, DnsRecordType.Txt);
    protected static readonly DnsRecordKey Spf = new(Name, DnsRecordType.Txt);
    protected static readonly DnsRecordKey Dmarc = new("_dmarc." + Name, DnsRecordType.Txt);
    protected static readonly string Proof = new('x', 84);

    protected readonly string worker = "dnsw_" + Guid.NewGuid().ToString("N");
    protected readonly InMemoryDnsZoneProvider zone = new(Zone, ["ns1.provider.test.", "ns2.provider.test."]);
    protected readonly FakeZones zones = new();
    protected readonly FakeNameServers lookup = new();
    protected NpgsqlDataSource workerSource = null!;
    protected PostgresDnsOperationQueue queue = null!;
    protected DnsPlanService plans = null!;
    protected DnsOperationService operations = null!;
    protected DnsConnection connected = null!;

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
        lookup.Zone = zone;
        plans = Plans(Include);
        queue = new(workerSource);
        operations = new(queue, zones, Settings, new(true));
        var connections = new PostgresDnsConnectionStore(database);
        connected = NewConnection(tenant, Zone, DnsCredentialKind.ManagedIdentity);
        Assert.Equal(DomainStatus.Success, await connections.CreateAsync(Actor, new(connected, null), "dns-consent-v1", Ct));
        await ExecuteAsync($"INSERT INTO email_dns_zone_grants(tenant_id,zone_resource,zone_name,created_by) VALUES ('{tenant}','{connected.ZoneResource}','{Zone}','{admin}')");
    }

    protected static DnsProvisioningSettings Settings => new(true, true);

    protected DnsPlanService Plans(string include)
    {
        var recordSettings = new DnsRecordsSettings(new(include), false, false);
        var policy = new DomainAdmissionPolicy(true);
        var keys = new PostgresDkimKeyStore(database, policy);
        var records = new DnsRecordsService(new PostgresDomainDnsStore(database), keys,
            new PostgresTransportConfigurationStore(database), lookup, new NoDomainMailCapabilities(), policy, recordSettings,
            new PostgresSenderReadinessStore(database), TimeProvider.System);
        var opener = new DnsZoneOpener(zones, new PostgresDnsZoneGrantStore(source, database), Settings);
        return new(records, new PostgresDnsConnectionStore(database), new PostgresDnsOperationStore(database), opener, lookup,
            keys, recordSettings, Settings);
    }

    public override async Task DisposeAsync()
    {
        if (workerSource is not null) await workerSource.DisposeAsync();
        await ExecuteAsync($"DROP OWNED BY {worker}; DROP ROLE {worker}");
        await base.DisposeAsync();
    }

    protected async Task<DnsPlan> PreviewAsync()
    {
        var result = await plans.PreviewAsync(Actor, domain, connected.Id, Ct);
        Assert.Equal(DnsPlanOutcome.Success, result.Outcome);
        return result.Plan!;
    }

    protected async Task<DnsOperation> ApplyAsync(DnsPlan plan, params Guid[] approved)
    {
        var result = await plans.ApplyAsync(Actor, domain, plan.Id, approved, Ct);
        Assert.Equal(DnsPlanOutcome.Success, result.Outcome);
        return result.Operation!;
    }

    protected async Task<DnsOperation> OperationAsync() => Assert.Single((await plans.ListAsync(Actor, domain, Ct)).Operations!);

    protected async Task<DnsOperation> RunAsync()
    {
        Assert.True(await operations.RunOnceAsync(Ct));
        return await OperationAsync();
    }

    protected async Task<long> OwnedAsync() => (long)(await ScalarAsync("SELECT count(*) FROM email_dns_owned_values"))!;

    protected static DnsPlannedChange At(DnsPlan plan, DnsRecordKey key) => Assert.Single(plan.Changes, x => x.Name == key.Name && x.Type == key.Type);

    protected async Task<DnsPlan> UndoAsync(Guid operationId)
    {
        var result = await plans.PreviewRollbackAsync(Actor, domain, operationId, Ct);
        Assert.Equal(DnsPlanOutcome.Success, result.Outcome);
        return result.Plan!;
    }

    protected async Task<DnsOperation> LatestAsync() => (await plans.ListAsync(Actor, domain, Ct)).Operations![0];

    protected async Task<DnsOperation> PublishAsync()
    {
        var plan = await PreviewAsync();
        await ApplyAsync(plan, plan.Changes.Where(x => x.RequiresApproval).Select(x => x.Id).ToArray());
        Assert.True(await operations.RunOnceAsync(Ct));
        return await LatestAsync();
    }

    protected sealed class FakeNameServers : IDnsLookup
    {
        public string? NameServer = "NS1.provider.test";
        /// <summary>What public DNS answers instead of the zone: null values mean it does not answer at all.</summary>
        public readonly Dictionary<string, string[]?> Public = [];
        public InMemoryDnsZoneProvider? Zone;

        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct)
        {
            if (type == DnsRecordType.Ns)
                return Task.FromResult(name == DnsApplyFixture.Zone && NameServer is not null
                    ? new DnsLookupResult(DnsLookupStatus.Ok, [new(NameServer, 3600)], name, false)
                    : new DnsLookupResult(DnsLookupStatus.Unavailable, [], name, false));
            var values = Public.TryGetValue(name, out var replaced) ? replaced : Zone?.Values(new(name, type))?.ToArray() ?? [];
            return Task.FromResult(values is null ? new DnsLookupResult(DnsLookupStatus.Unavailable, [], name, false)
                : new(values.Length == 0 ? DnsLookupStatus.NxDomain : DnsLookupStatus.Ok,
                    values.Select(x => new DnsAnswer(x, 300)).ToArray(), name, false));
        }
    }

    protected sealed class FakeZones : IDnsZoneProviderFactory
    {
        public InMemoryDnsZoneProvider Zone = null!;
        public Action? AfterWrite;
        public DnsSealedCredential Seal(DnsProviderKind provider, DnsCredentialKind credential, DnsCredentialInput input) =>
            new(DnsCredentialCheck.Invalid);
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
