using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresDkimKeyStore(TenantDatabase database, DomainAdmissionPolicy policy) : IDkimKeyStore
{
    public async Task<DkimListResult> ListAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return new(DomainStatus.NotFound);
        await using var command = new NpgsqlCommand("""
            SELECT id, public_key, created_at, CASE WHEN @eligible AND publication_domain_version=@version
                AND publication_verified_until > statement_timestamp() THEN publication_verified_until END, lifecycle_state FROM email_dkim_keys
            WHERE tenant_id=@tenant AND domain_id=@domain ORDER BY created_at, id
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("domain", domainId);
        command.Parameters.AddWithValue("eligible", domain.Domain.Verified && domain.Domain.Claimed);
        command.Parameters.AddWithValue("version", domain.Version);
        var keys = new List<PendingDkimKey>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            keys.Add(PendingDkimKey.From(new(new(actor.TenantId, domainId, reader.GetGuid(0), domain.Domain.Name),
                reader.GetString(1)), reader.GetFieldValue<DateTimeOffset>(2)) with
            {
                Status = reader.GetString(4),
                PublicationVerified = !reader.IsDBNull(3),
                PublicationVerifiedUntil = reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3)
            });
        return new(DomainStatus.Success, keys, domain.Domain.Name);
    }

    public async Task<(DomainStatus Status, DomainVerification? Domain, DomainReason Reason)> BeginAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null, default);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return (DomainStatus.NotFound, null, default);
        if (!domain.Domain.Verified || !domain.Domain.Claimed) return (DomainStatus.Conflict, null, DomainReason.NotVerified);
        if (!await HasCapacityAsync(scope, actor.TenantId, domainId, ct))
            return (DomainStatus.Conflict, null, DomainReason.LimitReached);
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
        if (await reserve.ExecuteScalarAsync(ct) is null) return (DomainStatus.Throttled, null, default);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, domain, default);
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

    public async Task<(DomainStatus Status, DkimPublicationAttempt? Attempt)> BeginPublicationAsync(
        MembershipActor actor, Guid domainId, Guid keyId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return (DomainStatus.NotFound, null);
        if (!domain.Domain.Verified || !domain.Domain.Claimed) return (DomainStatus.Conflict, null);
        // Tenant-first locking serializes all key mutations, but never holds locks across DNS I/O.
        await using var update = new NpgsqlCommand("""
            UPDATE email_dkim_keys SET publication_version=publication_version+1
            WHERE tenant_id=@tenant AND domain_id=@domain AND id=@key
                AND lifecycle_state IN ('pending','active')
            RETURNING public_key, publication_version
            """, scope.Connection, scope.Transaction);
        Bind(update, actor.TenantId, domainId, keyId);
        DkimPublicationAttempt attempt;
        await using (var reader = await update.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                await reader.DisposeAsync();
                var existing = await ReadStateAsync(scope, actor.TenantId, domainId, keyId, ct);
                return (existing is null ? DomainStatus.NotFound : DomainStatus.Conflict, null);
            }
            attempt = new(domain, new(new(actor.TenantId, domainId, keyId, domain.Domain.Name),
                reader.GetString(0)), reader.GetInt64(1));
        }
        if (!await PostgresDomainRegistrationStore.ReserveQueriesAsync(scope, actor.TenantId, 1, ct))
            return (DomainStatus.Throttled, null);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, attempt);
    }

    public async Task<DkimCreateResult> CompletePublicationAsync(MembershipActor actor, DkimPublicationAttempt attempt,
        DkimPublicationOutcome outcome, CancellationToken ct)
    {
        if (outcome is not (DkimPublicationOutcome.Verified or DkimPublicationOutcome.Missing or DkimPublicationOutcome.Unavailable))
            return new(DomainStatus.Invalid);
        var identity = attempt.Key.Identity;
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, identity.DomainId, ct);
        if (identity.TenantId != actor.TenantId || domain is null || !domain.Domain.Verified || !domain.Domain.Claimed ||
            domain.Version != attempt.Domain.Version || identity.DomainName != domain.Domain.Name)
            return new(DomainStatus.Conflict);
        await using var update = new NpgsqlCommand("""
            UPDATE email_dkim_keys SET publication_version=publication_version+1,
                publication_verified_until=CASE WHEN @unavailable THEN publication_verified_until
                    WHEN @matched THEN LEAST(clock_timestamp()+interval '24 hours', @domain_until) ELSE NULL END,
                publication_domain_version=CASE WHEN @unavailable THEN publication_domain_version
                    WHEN @matched THEN @domain_version ELSE NULL END
            WHERE tenant_id=@tenant AND domain_id=@domain AND id=@key AND publication_version=@version
                AND public_key=@public AND lifecycle_state IN ('pending','active')
            RETURNING created_at, CASE WHEN publication_domain_version=@domain_version
                AND publication_verified_until>statement_timestamp() THEN publication_verified_until END, lifecycle_state
            """, scope.Connection, scope.Transaction);
        Bind(update, actor.TenantId, identity.DomainId, identity.KeyId);
        update.Parameters.AddWithValue("version", attempt.Version);
        update.Parameters.AddWithValue("public", attempt.Key.PublicKey);
        update.Parameters.AddWithValue("unavailable", outcome == DkimPublicationOutcome.Unavailable);
        update.Parameters.AddWithValue("matched", outcome == DkimPublicationOutcome.Verified);
        update.Parameters.AddWithValue("domain_version", domain.Version);
        update.Parameters.AddWithValue("domain_until", domain.Domain.VerifiedUntil!.Value);
        PendingDkimKey result;
        await using (var reader = await update.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return new(DomainStatus.Conflict);
            result = PendingDkimKey.From(attempt.Key, reader.GetFieldValue<DateTimeOffset>(0)) with
            {
                Status = reader.GetString(2),
                PublicationVerified = !reader.IsDBNull(1),
                PublicationVerifiedUntil = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1)
            };
        }
        await using var audit = new NpgsqlCommand("""
            INSERT INTO email_dkim_audit(id,tenant_id,domain_id,key_id,actor_administrator_id,action)
            VALUES (@event,@tenant,@domain,@key,@actor,@action)
            """, scope.Connection, scope.Transaction);
        Bind(audit, actor.TenantId, identity.DomainId, identity.KeyId);
        audit.Parameters.AddWithValue("event", Guid.NewGuid());
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        audit.Parameters.AddWithValue("action", outcome switch
        {
            DkimPublicationOutcome.Verified => "dkim.publication_verified",
            DkimPublicationOutcome.Missing => "dkim.publication_missing",
            _ => "dkim.publication_unavailable"
        });
        await audit.ExecuteNonQueryAsync(ct);
        await scope.Transaction.CommitAsync(ct);
        return new(outcome switch
        {
            DkimPublicationOutcome.Verified => DomainStatus.Success,
            DkimPublicationOutcome.Missing => DomainStatus.ProofMissing,
            _ => DomainStatus.DnsUnavailable
        }, result);
    }

    public async Task<DomainStatus> ActivateAsync(MembershipActor actor, Guid domainId, Guid keyId,
        Guid? expectedActiveKeyId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return DomainStatus.NotFound;
        var state = await ReadStateAsync(scope, actor.TenantId, domainId, keyId, ct);
        if (state is null) return DomainStatus.NotFound;
        if (!domain.Domain.Verified || !domain.Domain.Claimed || !policy.IsAllowed(domain.Domain.Name) ||
            state != "pending") return DomainStatus.Conflict;
        await using var active = new NpgsqlCommand("""
            SELECT id FROM email_dkim_keys WHERE tenant_id=@tenant AND domain_id=@domain AND lifecycle_state='active'
            """, scope.Connection, scope.Transaction);
        active.Parameters.AddWithValue("tenant", actor.TenantId);
        active.Parameters.AddWithValue("domain", domainId);
        var current = (Guid?)await active.ExecuteScalarAsync(ct);
        if (current != expectedActiveKeyId) return DomainStatus.Conflict;
        if (current is Guid previous)
        {
            await using var retire = new NpgsqlCommand("""
                UPDATE email_dkim_keys SET lifecycle_state='retiring', publication_version=publication_version+1,
                    publication_verified_until=NULL, publication_domain_version=NULL
                WHERE tenant_id=@tenant AND domain_id=@domain AND id=@key AND lifecycle_state='active'
                """, scope.Connection, scope.Transaction);
            Bind(retire, actor.TenantId, domainId, previous);
            if (await retire.ExecuteNonQueryAsync(ct) != 1) return DomainStatus.Conflict;
            await LifecycleAuditAsync(scope, actor, domainId, previous, "dkim.retiring", ct);
        }
        await using var activate = new NpgsqlCommand("""
            UPDATE email_dkim_keys SET lifecycle_state='active', publication_version=publication_version+1
            WHERE tenant_id=@tenant AND domain_id=@domain AND id=@key AND lifecycle_state='pending'
                AND publication_domain_version=@domain_version AND publication_verified_until>clock_timestamp()
                AND @domain_until>clock_timestamp()
            """, scope.Connection, scope.Transaction);
        Bind(activate, actor.TenantId, domainId, keyId);
        activate.Parameters.AddWithValue("domain_version", domain.Version);
        activate.Parameters.AddWithValue("domain_until", domain.Domain.VerifiedUntil!.Value);
        // Any failure rolls back retirement and its audit as well.
        if (await activate.ExecuteNonQueryAsync(ct) != 1) return DomainStatus.Conflict;
        await LifecycleAuditAsync(scope, actor, domainId, keyId, "dkim.activated", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    public async Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid domainId, Guid keyId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        // Revocation must remain possible when ownership proof is stale or disabled.
        if (await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct) is null)
            return DomainStatus.NotFound;
        var state = await ReadStateAsync(scope, actor.TenantId, domainId, keyId, ct);
        if (state is null) return DomainStatus.NotFound;
        if (state == "revoked") return DomainStatus.Success;
        await using var command = new NpgsqlCommand("""
            UPDATE email_dkim_keys SET lifecycle_state='revoked', publication_version=publication_version+1,
                publication_verified_until=NULL, publication_domain_version=NULL
            WHERE tenant_id=@tenant AND domain_id=@domain AND id=@key AND lifecycle_state<>'revoked'
            """, scope.Connection, scope.Transaction);
        Bind(command, actor.TenantId, domainId, keyId);
        if (await command.ExecuteNonQueryAsync(ct) != 1) return DomainStatus.Conflict;
        await LifecycleAuditAsync(scope, actor, domainId, keyId, "dkim.revoked", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    private static async Task<string?> ReadStateAsync(TenantTransaction scope, Guid tenantId, Guid domainId, Guid keyId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT lifecycle_state FROM email_dkim_keys WHERE tenant_id=@tenant AND domain_id=@domain AND id=@key
            """, scope.Connection, scope.Transaction);
        Bind(command, tenantId, domainId, keyId);
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    private static async Task LifecycleAuditAsync(TenantTransaction scope, MembershipActor actor, Guid domainId,
        Guid keyId, string action, CancellationToken ct)
    {
        await using var audit = new NpgsqlCommand("""
            INSERT INTO email_dkim_audit(id,tenant_id,domain_id,key_id,actor_administrator_id,action)
            VALUES (@event,@tenant,@domain,@key,@actor,@action)
            """, scope.Connection, scope.Transaction);
        Bind(audit, actor.TenantId, domainId, keyId);
        audit.Parameters.AddWithValue("event", Guid.NewGuid());
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        audit.Parameters.AddWithValue("action", action);
        await audit.ExecuteNonQueryAsync(ct);
    }

    private static void Bind(NpgsqlCommand command, Guid tenantId, Guid domainId, Guid keyId)
    {
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("domain", domainId);
        command.Parameters.AddWithValue("key", keyId);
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
