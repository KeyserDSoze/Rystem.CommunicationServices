using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresSenderStore(TenantDatabase database, DomainAdmissionPolicy policy) : ISenderStore
{
    private const int MaximumSenders = 1000;
    private const string Columns = "tenant_id,id,domain_id,address,enabled,version,display_name,profile_version,service_id";

    public Task<SenderResult> CreateAsync(MembershipActor actor, Guid domainId, string? address, CancellationToken ct) =>
        CreateAsync(actor, domainId, address, null, ct);

    public async Task<SenderResult> CreateAsync(MembershipActor actor, Guid domainId, string? address, string? displayName, CancellationToken ct)
    {
        var name = SenderDisplayName.Normalize(displayName);
        if (actor.TenantId == Guid.Empty || domainId == Guid.Empty || SenderAddress.Normalize(address) is null)
            return new(DomainStatus.Invalid, Reason: DomainReason.AddressInvalid);
        if (displayName is not null && name is null) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct);
        if (domain is null) return new(DomainStatus.NotFound);
        var id = Guid.NewGuid();
        var identity = SenderIdentity.TryCreate(actor.TenantId, id, address, domain.Domain, true,
            await NowAsync(scope, ct), policy);
        if (identity is null)
            return new(DomainStatus.Conflict, Reason: domain.Domain.Verified && domain.Domain.Claimed && domain.Domain.Enabled
                ? DomainReason.AddressInvalid : DomainReason.NotVerified);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM email_senders WHERE tenant_id=@tenant", scope.Connection, scope.Transaction);
        count.Parameters.AddWithValue("tenant", actor.TenantId);
        if ((long)(await count.ExecuteScalarAsync(ct))! >= MaximumSenders) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);

        await using var insert = new NpgsqlCommand("""
            INSERT INTO email_senders(tenant_id,id,domain_id,address,display_name)
            SELECT @tenant,@id,@domain,@address,@name FROM email_domains
            WHERE tenant_id=@tenant AND id=@domain AND claimed AND enabled AND NOT retired
                AND verified_until > clock_timestamp()
            ON CONFLICT (tenant_id,domain_id,address) DO NOTHING
            """, scope.Connection, scope.Transaction);
        insert.Parameters.AddWithValue("tenant", actor.TenantId);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("domain", domainId);
        insert.Parameters.AddWithValue("address", identity.Address);
        insert.Parameters.AddWithValue("name", NpgsqlDbType.Text, (object?)name ?? DBNull.Value);
        int inserted;
        try { inserted = await insert.ExecuteNonQueryAsync(ct); }
        catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived)
        { return new(DomainStatus.Conflict, Reason: DomainReason.ServiceArchived); }
        if (inserted != 1) return new(DomainStatus.Conflict, Reason: DomainReason.AlreadyExists);
        await AuditAsync(scope, actor, id, "sender.created", ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, new(identity, 0, name, ServiceId: domain.Domain.ServiceId));
    }

    public async Task<SenderResult> SetEnabledAsync(MembershipActor actor, Guid senderId, bool enabled, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || senderId == Guid.Empty) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        if (await LockSenderAsync(scope, actor.TenantId, senderId, ct) is not { } current) return new(DomainStatus.NotFound);
        // Disabling remains possible even after domain retirement; enabling always rechecks eligibility.
        if (enabled)
        {
            var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, current.Identity.DomainId, ct);
            if (domain is null || !(current.Identity with { Enabled = true }).IsEligible(domain.Domain, true, await NowAsync(scope, ct), policy))
                return new(DomainStatus.Conflict);
        }
        if (current.Identity.Enabled == enabled) return new(DomainStatus.Success, current);

        await using var update = new NpgsqlCommand("""
            UPDATE email_senders s SET enabled=@enabled, version=version+1
            WHERE tenant_id=@tenant AND id=@id AND
                (NOT @enabled OR EXISTS (SELECT 1 FROM email_domains d
                    WHERE d.tenant_id=s.tenant_id AND d.id=s.domain_id AND d.claimed AND d.enabled
                        AND NOT d.retired AND d.verified_until > clock_timestamp()))
            """, scope.Connection, scope.Transaction);
        update.Parameters.AddWithValue("tenant", actor.TenantId);
        update.Parameters.AddWithValue("id", senderId);
        update.Parameters.AddWithValue("enabled", enabled);
        if (await update.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        await AuditAsync(scope, actor, senderId, enabled ? "sender.enabled" : "sender.disabled", ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, current with { Identity = current.Identity with { Enabled = enabled }, Version = current.Version + 1 });
    }

    public async Task<SenderResult> SetDisplayNameAsync(MembershipActor actor, Guid senderId, long expectedVersion, string? displayName, CancellationToken ct)
    {
        var name = SenderDisplayName.Normalize(displayName);
        if (actor.TenantId == Guid.Empty || senderId == Guid.Empty || expectedVersion < 0 ||
            (displayName is not null && name is null))
            return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        if (await LockSenderAsync(scope, actor.TenantId, senderId, ct) is not { } current) return new(DomainStatus.NotFound);
        if (current.ProfileVersion != expectedVersion) return new(DomainStatus.Conflict);
        if (string.Equals(current.DisplayName, name, StringComparison.Ordinal)) return new(DomainStatus.Success, current);

        // version is left alone: a rename must not invalidate queued messages.
        await using var update = new NpgsqlCommand("""
            UPDATE email_senders SET display_name=@name, profile_version=profile_version+1
            WHERE tenant_id=@tenant AND id=@id
            """, scope.Connection, scope.Transaction);
        update.Parameters.AddWithValue("tenant", actor.TenantId);
        update.Parameters.AddWithValue("id", senderId);
        update.Parameters.AddWithValue("name", NpgsqlDbType.Text, (object?)name ?? DBNull.Value);
        if (await update.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        await AuditAsync(scope, actor, senderId, "sender.display_name_changed", ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, current with { DisplayName = name, ProfileVersion = current.ProfileVersion + 1 });
    }

    public async Task<SenderListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null)
    {
        if (actor.TenantId == Guid.Empty || limit is < 1 or > 100) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM email_senders WHERE tenant_id=@tenant AND (@after IS NULL OR id>@after)
                AND (@service IS NULL OR service_id=@service) ORDER BY id LIMIT @limit
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var senders = new List<StoredSender>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) senders.Add(Read(reader));
        return new(DomainStatus.Success, senders);
    }

    private static StoredSender Read(NpgsqlDataReader reader) =>
        new(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetBoolean(4)), reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7), reader.GetGuid(8));

    private static async Task<StoredSender?> LockSenderAsync(TenantTransaction scope, Guid tenantId, Guid senderId, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand($"SELECT {Columns} FROM email_senders WHERE tenant_id=@tenant AND id=@id FOR UPDATE", scope.Connection, scope.Transaction);
        read.Parameters.AddWithValue("tenant", tenantId);
        read.Parameters.AddWithValue("id", senderId);
        await using var reader = await read.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    private static async Task<DateTimeOffset> NowAsync(TenantTransaction scope, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", scope.Connection, scope.Transaction);
        var now = (DateTime)(await command.ExecuteScalarAsync(ct))!;
        return new DateTimeOffset(now, TimeSpan.Zero);
    }

    private static async Task AuditAsync(TenantTransaction scope, MembershipActor actor, Guid senderId, string action, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO email_sender_audit(id,tenant_id,sender_id,actor_administrator_id,action)
            VALUES (@event,@tenant,@sender,@actor,@action)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("event", Guid.NewGuid());
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("sender", senderId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("action", action);
        await command.ExecuteNonQueryAsync(ct);
    }
}
