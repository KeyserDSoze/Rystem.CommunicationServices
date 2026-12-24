using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsConnectionPersistenceTests : DnsPersistenceFixture
{
    private static readonly ProtectedCredential Envelope = new("dns-kek", Enumerable.Range(0, 60).Select(x => (byte)x).ToArray());
    private PostgresDnsConnectionStore Store => new(database);

    private async Task<DnsConnection> CreateAsync(string zone = "example.test",
        DnsCredentialKind kind = DnsCredentialKind.ServicePrincipal)
    {
        var item = NewConnection(tenant, zone, kind);
        Assert.Equal(DomainStatus.Success, await Store.CreateAsync(Actor,
            new(item, kind == DnsCredentialKind.ServicePrincipal ? Envelope : null), "dns-consent-v1", Ct));
        return item;
    }

    [Fact]
    public async Task A_connection_with_its_consent_and_audit_is_visible_only_to_its_organization()
    {
        var saved = await CreateAsync();
        var (status, listed) = await Store.ListAsync(Actor, Ct);
        var item = Assert.Single(listed!);
        Assert.Equal(DomainStatus.Success, status);
        Assert.Equal((saved.Id, saved.ZoneResource, saved.ZoneName, saved.DirectoryId, saved.ApplicationId, DnsConnectionStatus.Active),
            (item.Id, item.ZoneResource, item.ZoneName, item.DirectoryId, item.ApplicationId, item.Status));
        Assert.Equal([DnsRecordType.Txt, DnsRecordType.Mx], item.Types);
        var stored = (await Store.ReadAsync(Actor, saved.Id, Ct)).Stored!;
        Assert.Equal(Envelope.KeyId, stored.Secret!.KeyId);
        Assert.Equal(Envelope.Envelope, stored.Secret.Envelope);

        Assert.Empty((await Store.ListAsync(Foreign, Ct)).Connections!);
        Assert.Equal(DomainStatus.NotFound, (await Store.ReadAsync(Foreign, saved.Id, Ct)).Status);
        Assert.Equal(DomainStatus.NotFound, await Store.RevokeAsync(Foreign, saved.Id, Ct));
        Assert.Equal(DomainStatus.NotFound, await Store.SaveCheckAsync(Foreign, saved.Id, DnsConnectionStatus.Active,
            DnsProviderStatus.Success, null, Ct));
        foreach (var table in new[] { "email_dns_connections", "email_dns_consents", "email_dns_audit" })
        {
            Assert.Equal(1L, await AsTenantAsync(tenant, $"SELECT count(*) FROM {table}"));
            Assert.Equal(0L, await AsTenantAsync(foreignTenant, $"SELECT count(*) FROM {table}"));
            Assert.Equal(0L, await AsTenantAsync(null, $"SELECT count(*) FROM {table}"));
        }
        Assert.Equal((admin, "dns-consent-v1", saved.ZoneResource), await ConsentAsync());
        Assert.Equal("connection.created", await ScalarAsync("SELECT action FROM email_dns_audit"));
    }

    private async Task<(Guid, string, string)> ConsentAsync()
    {
        await using var command = source.CreateCommand("SELECT actor_administrator_id, consent_version, zone_resource FROM email_dns_consents");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
    }

    [Fact]
    public async Task Only_a_current_administrator_of_the_organization_may_act()
    {
        var saved = await CreateAsync();
        await ExecuteAsync($"UPDATE administrators SET version=1 WHERE id='{admin}'");
        Assert.Equal(DomainStatus.Forbidden, (await Store.BeginAsync(Actor, 1, Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden, (await Store.ListAsync(Actor, Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden, (await Store.ReadAsync(Actor, saved.Id, Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden, await Store.CreateAsync(Actor, new(NewConnection(tenant, "two.test"), Envelope), "dns-consent-v1", Ct));
        Assert.Equal(DomainStatus.Forbidden, await Store.RevokeAsync(Actor, saved.Id, Ct));
    }

    [Fact]
    public async Task A_zone_has_one_connection_until_it_is_revoked()
    {
        var first = await CreateAsync();
        Assert.Equal(DomainStatus.Conflict, await Store.CreateAsync(Actor, new(NewConnection(tenant), Envelope), "dns-consent-v1", Ct));
        Assert.Equal(DomainStatus.Success, await Store.RevokeAsync(Actor, first.Id, Ct));
        await CreateAsync();
        Assert.Equal(2, (await Store.ListAsync(Actor, Ct)).Connections!.Count);
    }

    [Fact]
    public async Task Revocation_erases_the_secret_and_cannot_be_undone()
    {
        var saved = await CreateAsync();
        Assert.Equal(DomainStatus.Success, await Store.RevokeAsync(Actor, saved.Id, Ct));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_dns_connections WHERE secret_envelope IS NULL AND secret_key_id IS NULL AND status='revoked' AND revoked_at IS NOT NULL"));
        var stored = (await Store.ReadAsync(Actor, saved.Id, Ct)).Stored!;
        Assert.Null(stored.Secret);
        Assert.Equal(DnsConnectionStatus.Revoked, stored.Connection.Status);
        Assert.Equal(DomainStatus.Conflict, await Store.SaveCheckAsync(Actor, saved.Id, DnsConnectionStatus.Active,
            DnsProviderStatus.Success, Envelope, Ct));
        Assert.Equal(DomainStatus.Success, await Store.RevokeAsync(Actor, saved.Id, Ct));
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            AsTenantAsync(tenant, "UPDATE email_dns_connections SET status='active', revoked_at=NULL"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
    }

    [Fact]
    public async Task A_check_saves_its_outcome_and_a_replacement_secret()
    {
        var saved = await CreateAsync();
        var replacement = new ProtectedCredential("dns-kek-2", [9, 9, 9, 9]);
        Assert.Equal(DomainStatus.Success, await Store.SaveCheckAsync(Actor, saved.Id, DnsConnectionStatus.CheckFailed,
            DnsProviderStatus.Unauthorized, replacement, Ct));
        var stored = (await Store.ReadAsync(Actor, saved.Id, Ct)).Stored!;
        Assert.Equal((DnsConnectionStatus.CheckFailed, (DnsProviderStatus?)DnsProviderStatus.Unauthorized),
            (stored.Connection.Status, stored.Connection.LastCheck));
        Assert.Equal(replacement.Envelope, stored.Secret!.Envelope);
    }

    [Fact]
    public async Task A_managed_identity_connection_holds_no_secret()
    {
        var saved = await CreateAsync(kind: DnsCredentialKind.ManagedIdentity);
        Assert.Null((await Store.ReadAsync(Actor, saved.Id, Ct)).Stored!.Secret);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(tenant,
            "UPDATE email_dns_connections SET secret_key_id='k', secret_envelope='\\x01'"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
    }

    [Theory]
    [InlineData("DELETE FROM email_dns_connections")]
    [InlineData("DELETE FROM email_dns_consents")]
    [InlineData("DELETE FROM email_dns_audit")]
    [InlineData("UPDATE email_dns_consents SET consent_version='x'")]
    [InlineData("UPDATE email_dns_audit SET action='connection.revoked'")]
    [InlineData("UPDATE email_dns_connections SET zone_resource='x'")]
    [InlineData("UPDATE email_dns_connections SET tenant_id=gen_random_uuid()")]
    [InlineData("UPDATE email_dns_connections SET record_types='{TXT}'")]
    [InlineData("UPDATE email_dns_connections SET application_id=gen_random_uuid()")]
    public async Task The_tenant_login_cannot_rewrite_what_was_consented(string statement)
    {
        await CreateAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(tenant, statement));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
    }

    [Fact]
    public async Task Provider_calls_are_limited_per_organization_and_minute_and_report_its_domains()
    {
        var (status, domains) = await Store.BeginAsync(Actor, 1, Ct);
        Assert.Equal((DomainStatus.Success, "mail.example.test"), (status, Assert.Single(domains!)));
        for (var call = 1; call < PostgresDnsConnectionStore.ProviderCallsPerMinute; call++)
            Assert.Equal(DomainStatus.Success, (await Store.BeginAsync(Actor, 1, Ct)).Status);
        Assert.Equal(DomainStatus.Throttled, (await Store.BeginAsync(Actor, 1, Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await Store.BeginAsync(Actor, 0, Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await Store.BeginAsync(Foreign, 1, Ct)).Status);
        await ExecuteAsync("UPDATE email_dns_provider_budget SET started_at = clock_timestamp() - interval '61 seconds'");
        Assert.Equal(DomainStatus.Success, (await Store.BeginAsync(Actor, 1, Ct)).Status);
    }
}
