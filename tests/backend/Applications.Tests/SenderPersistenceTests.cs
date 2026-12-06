using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SenderPersistenceTests : IAsyncLifetime
{
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string role = "sender_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private readonly Guid tenant = Guid.NewGuid(), foreignTenant = Guid.NewGuid(), admin = Guid.NewGuid(), otherAdmin = Guid.NewGuid();
    private readonly Guid domain = Guid.NewGuid(), foreignDomain = Guid.NewGuid();
    private NpgsqlDataSource source = null!;
    private TenantDatabase database = null!;
    private PostgresSenderStore store = null!;
    private MembershipActor Actor => new(tenant, admin, 0);
    private CancellationToken Ct => CancellationToken.None;

    public async Task InitializeAsync()
    {
        await using var root = new NpgsqlConnection(connection);
        await root.OpenAsync();
        await using (var setup = new NpgsqlCommand($"CREATE SCHEMA {schema}; CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;", root))
            await setup.ExecuteNonQueryAsync();
        var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
        source = NpgsqlDataSource.Create(scoped.ConnectionString);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Tenant'),('{foreignTenant}','Other');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','admin','unused',false,0),('{foreignTenant}','{otherAdmin}','other','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour'),
                    ('{foreignTenant}','{foreignDomain}','other.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT SELECT, UPDATE(name) ON tenants TO {role};
            GRANT SELECT, UPDATE(version) ON administrators TO {role};
            GRANT SELECT, UPDATE(verification_version) ON email_domains TO {role};
            GRANT SELECT, INSERT(tenant_id,id,domain_id,address), UPDATE(enabled,version) ON email_senders TO {role};
            GRANT SELECT, INSERT ON email_sender_audit TO {role};
            GRANT SELECT, INSERT(tenant_id,id,name), UPDATE(enabled,version) ON email_sender_groups TO {role};
            GRANT SELECT, INSERT, DELETE ON email_sender_group_members TO {role};
            GRANT SELECT, INSERT ON email_sender_group_audit TO {role};
            GRANT EXECUTE ON FUNCTION rystem_dns_reserve_manual() TO {role};
            """);
        scoped.Username = role;
        scoped.Password = password;
        database = new(source, scoped.ConnectionString);
        await database.ValidateAsync();
        store = new(database, new DomainAdmissionPolicy(allowTestDomains: true));
    }

    public async Task DisposeAsync()
    {
        if (database is not null) await database.DisposeAsync();
        if (source is not null) await source.DisposeAsync();
        await using var root = new NpgsqlConnection(connection);
        await root.OpenAsync();
        await using var cleanup = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP ROLE IF EXISTS {role};", root);
        await cleanup.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Concurrent_duplicate_is_rejected_and_mutations_are_audited()
    {
        var results = await Task.WhenAll(store.CreateAsync(Actor, domain, "Sales@MAIL.TEST", Ct),
            store.CreateAsync(Actor, domain, "Sales@mail.test", Ct));
        var created = Assert.Single(results, x => x.Status == DomainStatus.Success).Sender!;
        Assert.Single(results, x => x.Status == DomainStatus.Conflict);
        Assert.Equal("Sales@mail.test", created.Identity.Address);
        Assert.Equal(0L, created.Version);
        Assert.Equal(DomainStatus.Success, (await store.CreateAsync(Actor, domain, "sales@mail.test", Ct)).Status);
        var disabled = (await store.SetEnabledAsync(Actor, created.Identity.Id, false, Ct)).Sender!;
        Assert.False(disabled.Identity.Enabled);
        Assert.Equal(1L, disabled.Version);
        Assert.Equal(1L, (await store.SetEnabledAsync(Actor, created.Identity.Id, false, Ct)).Sender!.Version);
        Assert.Equal(2L, (await store.SetEnabledAsync(Actor, created.Identity.Id, true, Ct)).Sender!.Version);
        Assert.Equal(2, (await store.ListAsync(Actor, null, 100, Ct)).Senders!.Count);
        await using var count = source.CreateCommand("SELECT count(*) FROM email_sender_audit");
        Assert.Equal(4L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Denies_foreign_ids_stale_actors_expired_and_retired_domains()
    {
        Assert.Equal(DomainStatus.NotFound, (await store.CreateAsync(Actor, foreignDomain, "a@other.test", Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await store.CreateAsync(Actor, domain, "a@child.mail.test", Ct)).Status);
        var other = new MembershipActor(foreignTenant, otherAdmin, 0);
        var foreign = (await store.CreateAsync(other, foreignDomain, "a@other.test", Ct)).Sender!;
        Assert.Equal(DomainStatus.NotFound, (await store.SetEnabledAsync(Actor, foreign.Identity.Id, false, Ct)).Status);
        Assert.Empty((await store.ListAsync(Actor, null, 100, Ct)).Senders!);
        Assert.Equal(DomainStatus.Forbidden, (await store.CreateAsync(Actor with { Version = 1 }, domain, "a@mail.test", Ct)).Status);
        var sender = (await store.CreateAsync(Actor, domain, "a@mail.test", Ct)).Sender!;
        await Execute($"UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 second' WHERE id='{domain}'");
        Assert.Equal(DomainStatus.Conflict, (await store.CreateAsync(Actor, domain, "b@mail.test", Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await store.SetEnabledAsync(Actor, sender.Identity.Id, false, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await store.SetEnabledAsync(Actor, sender.Identity.Id, true, Ct)).Status);
        await Execute($"UPDATE email_domains SET retired=true,claimed=false,enabled=false,verified_until=NULL WHERE id='{domain}'");
        var replacement = Guid.NewGuid();
        await Execute($"INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until) VALUES ('{tenant}','{replacement}','mail.test',repeat('y',84),true,clock_timestamp()+interval '1 hour')");
        Assert.Equal(DomainStatus.Conflict, (await store.SetEnabledAsync(Actor, sender.Identity.Id, true, Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await store.CreateAsync(Actor, replacement, "a@mail.test", Ct)).Status);

        await using var scope = await database.OpenAsync(tenant, Ct);
        await using var visible = new NpgsqlCommand("SELECT count(*) FROM email_senders WHERE tenant_id=@foreign", scope.Connection, scope.Transaction);
        visible.Parameters.AddWithValue("foreign", foreignTenant);
        Assert.Equal(0L, (long)(await visible.ExecuteScalarAsync())!);
        await using var write = new NpgsqlCommand("UPDATE email_senders SET enabled=false WHERE tenant_id=@foreign", scope.Connection, scope.Transaction);
        write.Parameters.AddWithValue("foreign", foreignTenant);
        Assert.Equal(0, await write.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Groups_span_own_domains_and_version_fence_concurrent_changes()
    {
        var groups = new PostgresSenderGroupStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        var second = Guid.NewGuid();
        await Execute($"INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until) VALUES ('{tenant}','{second}','second.test',repeat('z',84),true,clock_timestamp()+interval '1 hour')");
        var firstSender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var secondSender = (await store.CreateAsync(Actor,second,"b@second.test",Ct)).Sender!.Identity.Id;
        var foreign = (await store.CreateAsync(new(foreignTenant,otherAdmin,0),foreignDomain,"c@other.test",Ct)).Sender!.Identity.Id;
        var group = (await groups.CreateAsync(Actor,"Operations",Ct)).Group!;
        Assert.Equal(DomainStatus.Conflict,(await groups.CreateAsync(Actor,"Operations",Ct)).Status);
        Assert.Equal(DomainStatus.NotFound,(await groups.SetMemberAsync(Actor,group.Id,0,foreign,true,Ct)).Status);
        var results = await Task.WhenAll(groups.SetMemberAsync(Actor,group.Id,0,firstSender,true,Ct),
            groups.SetMemberAsync(Actor,group.Id,0,secondSender,true,Ct));
        var one = Assert.Single(results,x=>x.Status==DomainStatus.Success).Group!;
        Assert.Single(results,x=>x.Status==DomainStatus.Conflict);
        var missing = one.SenderIds.Contains(firstSender) ? secondSender : firstSender;
        var both = (await groups.SetMemberAsync(Actor,group.Id,1,missing,true,Ct)).Group!;
        Assert.Equal(2L,both.Version);
        Assert.Equal(2,both.SenderIds.Count);
        Assert.Contains(firstSender,both.SenderIds);
        Assert.Contains(secondSender,both.SenderIds);
        Assert.Equal(DomainStatus.Conflict,(await groups.SetMemberAsync(Actor,group.Id,2,firstSender,true,Ct)).Status);
        Assert.Equal(DomainStatus.Success,(await groups.SetEnabledAsync(Actor,group.Id,2,false,Ct)).Status);
        Assert.Equal(DomainStatus.Success,(await groups.SetMemberAsync(Actor,group.Id,3,firstSender,false,Ct)).Status);
        Assert.Equal(DomainStatus.Conflict,(await groups.SetMemberAsync(Actor,group.Id,4,firstSender,true,Ct)).Status);
        Assert.Equal(DomainStatus.Success,(await groups.SetEnabledAsync(Actor,group.Id,4,true,Ct)).Status);
        await store.SetEnabledAsync(Actor,firstSender,false,Ct);
        Assert.Equal(DomainStatus.Conflict,(await groups.SetMemberAsync(Actor,group.Id,5,firstSender,true,Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden,(await groups.SetEnabledAsync(Actor with {Version=1},group.Id,5,false,Ct)).Status);
        var listed = Assert.Single((await groups.ListAsync(Actor,null,100,Ct)).Groups!);
        Assert.Equal(5L,listed.Version);
        Assert.Single(listed.SenderIds);
        Assert.Empty((await groups.ListAsync(new(foreignTenant,otherAdmin,0),null,100,Ct)).Groups!);
        await using var count = source.CreateCommand("SELECT count(*) FROM email_sender_group_audit");
        Assert.Equal(6L,(long)(await count.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" bad")]
    [InlineData("bad ")]
    [InlineData("bad\\nname")]
    public async Task Rejects_invalid_group_names(string? name)
    {
        var groups = new PostgresSenderGroupStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        Assert.Equal(DomainStatus.Invalid,(await groups.CreateAsync(Actor,name,Ct)).Status);
    }

    private async Task Execute(string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
