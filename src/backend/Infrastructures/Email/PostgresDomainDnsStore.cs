using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresDomainDnsStore(TenantDatabase database) : IDomainDnsStore
{
    public async Task<(DomainStatus Status, DomainDnsState? State)> ReadAsync(MembershipActor actor, Guid domainId,
        int attempts, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return (DomainStatus.NotFound, null);
        if (attempts > 0 && !await PostgresDomainRegistrationStore.ReserveQueriesAsync(scope, actor.TenantId, attempts, ct))
            return (DomainStatus.Throttled, null);
        string? relayHost = null, include = null;
        await using (var command = new NpgsqlCommand(
            "SELECT relay_host, spf_include FROM email_dns_domain_settings WHERE tenant_id=@tenant AND domain_id=@domain",
            scope.Connection, scope.Transaction))
        {
            command.Parameters.AddWithValue("tenant", actor.TenantId);
            command.Parameters.AddWithValue("domain", domainId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                (relayHost, include) = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, new(domain.Domain, relayHost, include));
    }

    public async Task<DomainStatus> SaveSpfIncludeAsync(MembershipActor actor, Guid domainId, string relayHost,
        string? include, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        if (await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct) is null)
            return DomainStatus.NotFound;
        await using var save = new NpgsqlCommand("""
            INSERT INTO email_dns_domain_settings(tenant_id, domain_id, relay_host, spf_include)
            VALUES (@tenant, @domain, @relay, @include)
            ON CONFLICT (tenant_id, domain_id) DO UPDATE SET relay_host = @relay, spf_include = @include,
                updated_at = clock_timestamp()
            """, scope.Connection, scope.Transaction);
        save.Parameters.AddWithValue("tenant", actor.TenantId);
        save.Parameters.AddWithValue("domain", domainId);
        save.Parameters.AddWithValue("relay", relayHost);
        save.Parameters.AddWithValue("include", NpgsqlDbType.Text, (object?)include ?? DBNull.Value);
        await save.ExecuteNonQueryAsync(ct);
        await using var audit = new NpgsqlCommand("""
            INSERT INTO email_domain_audit(id, tenant_id, domain_id, actor_administrator_id, action)
            VALUES (@event, @tenant, @domain, @actor, 'domain.dns_settings_saved')
            """, scope.Connection, scope.Transaction);
        audit.Parameters.AddWithValue("event", Guid.NewGuid());
        audit.Parameters.AddWithValue("tenant", actor.TenantId);
        audit.Parameters.AddWithValue("domain", domainId);
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        await audit.ExecuteNonQueryAsync(ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }
}
