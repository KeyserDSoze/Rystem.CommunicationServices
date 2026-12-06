using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresDkimKeyStore(TenantDatabase database) : IDkimKeyStore
{
    public async Task<DkimListResult> ListAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return new(DomainStatus.NotFound);
        await using var command = new NpgsqlCommand("""
            SELECT id, public_key, created_at FROM email_dkim_keys
            WHERE tenant_id=@tenant AND domain_id=@domain ORDER BY created_at, id
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("domain", domainId);
        var keys = new List<PendingDkimKey>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            keys.Add(PendingDkimKey.From(new(new(actor.TenantId, domainId, reader.GetGuid(0), domain.Domain.Name),
                reader.GetString(1)), reader.GetFieldValue<DateTimeOffset>(2)));
        return new(DomainStatus.Success, keys);
    }

    public async Task<(DomainStatus Status, DomainVerification? Domain)> BeginAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return (DomainStatus.NotFound, null);
        if (!domain.Domain.Verified || !domain.Domain.Claimed || !await HasCapacityAsync(scope, actor.TenantId, domainId, ct))
            return (DomainStatus.Conflict, null);
        await using var reserve = new NpgsqlCommand("""
            INSERT INTO email_dkim_creation_windows(tenant_id,started_at,attempts)
            VALUES (@tenant,clock_timestamp(),1)
            ON CONFLICT (tenant_id) DO UPDATE SET
                started_at = CASE WHEN email_dkim_creation_windows.started_at <= clock_timestamp() - interval '1 minute'
                    THEN clock_timestamp() ELSE email_dkim_creation_windows.started_at END,
                attempts = CASE WHEN email_dkim_creation_windows.started_at <= clock_timestamp() - interval '1 minute'
                    THEN 1 ELSE email_dkim_creation_windows.attempts + 1 END
            WHERE email_dkim_creation_windows.started_at <= clock_timestamp() - interval '1 minute'
                OR email_dkim_creation_windows.attempts < 3
            RETURNING attempts
            """, scope.Connection, scope.Transaction);
        reserve.Parameters.AddWithValue("tenant", actor.TenantId);
        if (await reserve.ExecuteScalarAsync(ct) is null) return (DomainStatus.Throttled, null);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, domain);
    }

    public async Task<DkimCreateResult> CompleteAsync(MembershipActor actor, DomainVerification domain,
        DkimCreationMaterial key, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var identity = key.PublicKey.Identity;
        var current = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domain.Domain.Id, ct);
        if (current is null || !current.Domain.Verified || !current.Domain.Claimed ||
            current.Version != domain.Version || identity.TenantId != actor.TenantId ||
            identity.DomainId != current.Domain.Id || identity.DomainName != current.Domain.Name ||
            !await HasCapacityAsync(scope, actor.TenantId, identity.DomainId, ct))
            return new(DomainStatus.Conflict);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope)
            VALUES (@tenant,@domain,@id,@public,@wrapping,@envelope) RETURNING created_at
            """, scope.Connection, scope.Transaction);
        insert.Parameters.AddWithValue("tenant", actor.TenantId);
        insert.Parameters.AddWithValue("domain", identity.DomainId);
        insert.Parameters.AddWithValue("id", identity.KeyId);
        insert.Parameters.AddWithValue("public", key.PublicKey.PublicKey);
        insert.Parameters.AddWithValue("wrapping", key.WrappingKeyId);
        insert.Parameters.AddWithValue("envelope", key.Envelope);
        var created = (DateTime)(await insert.ExecuteScalarAsync(ct))!;
        await using var audit = new NpgsqlCommand("""
            INSERT INTO email_dkim_audit(id,tenant_id,domain_id,key_id,actor_administrator_id,action)
            VALUES (@event,@tenant,@domain,@key,@actor,'dkim.created')
            """, scope.Connection, scope.Transaction);
        audit.Parameters.AddWithValue("event", Guid.NewGuid());
        audit.Parameters.AddWithValue("tenant", actor.TenantId);
        audit.Parameters.AddWithValue("domain", identity.DomainId);
        audit.Parameters.AddWithValue("key", identity.KeyId);
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        await audit.ExecuteNonQueryAsync(ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, PendingDkimKey.From(key.PublicKey, new DateTimeOffset(created)));
    }

    private static async Task<bool> HasCapacityAsync(TenantTransaction scope, Guid tenant, Guid domain, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(id) < 100 AND count(id) FILTER (WHERE domain_id=@domain) < 4
            FROM email_dkim_keys WHERE tenant_id=@tenant
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("domain", domain);
        return await command.ExecuteScalarAsync(ct) is true;
    }
}
