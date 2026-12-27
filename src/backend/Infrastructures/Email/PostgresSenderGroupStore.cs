using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresSenderGroupStore(TenantDatabase database, DomainAdmissionPolicy policy) : ISenderGroupStore
{
    private const int MaximumGroups = 100;
    private const int MaximumMembers = 100;

    public async Task<SenderGroupResult> CreateAsync(MembershipActor actor, string? name, CancellationToken ct,
        Guid? serviceId = null)
    {
        if (actor.TenantId == Guid.Empty || !SenderGroupName.IsValid(name)) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        await using var count = Command(scope, "SELECT count(*) FROM email_sender_groups WHERE tenant_id=@tenant", actor.TenantId);
        if ((long)(await count.ExecuteScalarAsync(ct))! >= MaximumGroups) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
        switch (await ServiceAreas.StateAsync(scope, actor.TenantId, serviceId, ct))
        {
            case ServiceAreaState.Unknown: return new(DomainStatus.NotFound);
            case ServiceAreaState.Archived: return new(DomainStatus.Conflict, Reason: DomainReason.ServiceArchived);
        }
        var id = Guid.NewGuid();
        await using var insert = Command(scope, """
            INSERT INTO email_sender_groups(tenant_id,id,name,service_id) VALUES (@tenant,@id,@name,@service)
            ON CONFLICT (tenant_id,service_id,name) DO NOTHING
            """, actor.TenantId, id);
        insert.Parameters.AddWithValue("name", name!);
        insert.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict, Reason: DomainReason.AlreadyExists);
        await AuditAsync(scope, actor, id, null, "group.created", ct);
        var created = await ReadAsync(scope, actor.TenantId, id, ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, created);
    }

    public async Task<SenderGroupResult> SetEnabledAsync(MembershipActor actor, Guid groupId, long expectedVersion, bool enabled, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || groupId == Guid.Empty || expectedVersion < 0) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var group = await ReadAsync(scope, actor.TenantId, groupId, ct);
        if (group is null) return new(DomainStatus.NotFound);
        if (group.Version != expectedVersion) return new(DomainStatus.Conflict);
        if (group.Enabled == enabled) return new(DomainStatus.Success, group);
        await using var update = Command(scope, """
            UPDATE email_sender_groups SET enabled=@enabled,version=version+1
            WHERE tenant_id=@tenant AND id=@id AND version=@version
            """, actor.TenantId, groupId);
        update.Parameters.AddWithValue("enabled", enabled);
        update.Parameters.AddWithValue("version", expectedVersion);
        if (await update.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        await AuditAsync(scope, actor, groupId, null, enabled ? "group.enabled" : "group.disabled", ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, group with { Enabled=enabled, Version=group.Version+1 });
    }

    public async Task<SenderGroupResult> SetMemberAsync(MembershipActor actor, Guid groupId, long expectedVersion, Guid senderId, bool included, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || groupId == Guid.Empty || senderId == Guid.Empty || expectedVersion < 0)
            return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var group = await ReadAsync(scope, actor.TenantId, groupId, ct);
        if (group is null) return new(DomainStatus.NotFound);
        if (group.Version != expectedVersion) return new(DomainStatus.Conflict, Reason: DomainReason.VersionConflict);
        var contains = group.SenderIds.Contains(senderId);
        if (included)
        {
            if (!group.Enabled) return new(DomainStatus.Conflict);
            if (contains) return new(DomainStatus.Conflict, Reason: DomainReason.AlreadyExists);
            if (group.SenderIds.Count >= MaximumMembers) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
            SenderIdentity sender;
            // A sender of another service is like one that does not exist.
            await using (var read = Command(scope, """
                SELECT domain_id,address,enabled FROM email_senders WHERE tenant_id=@tenant AND id=@id AND service_id=@service
                FOR UPDATE
                """, actor.TenantId, senderId))
            {
                read.Parameters.AddWithValue("service", group.ServiceId);
                await using var reader = await read.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return new(DomainStatus.NotFound);
                sender = new(actor.TenantId,senderId,reader.GetGuid(0),reader.GetString(1),reader.GetBoolean(2));
            }
            var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, sender.DomainId, ct);
            await using var clock = Command(scope, "SELECT clock_timestamp()", actor.TenantId);
            var now = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(ct))!, TimeSpan.Zero);
            if (domain is null || !sender.IsEligible(domain.Domain,true,now,policy)) return new(DomainStatus.Conflict);
            await using var insert = Command(scope, """
                INSERT INTO email_sender_group_members(tenant_id,group_id,sender_id)
                SELECT @tenant,@id,s.id FROM email_senders s JOIN email_domains d
                    ON d.tenant_id=s.tenant_id AND d.id=s.domain_id
                WHERE s.tenant_id=@tenant AND s.id=@sender AND s.enabled AND d.enabled AND d.claimed
                    AND NOT d.retired AND d.verified_until > clock_timestamp()
                ON CONFLICT DO NOTHING
                """, actor.TenantId, groupId);
            insert.Parameters.AddWithValue("sender",senderId);
            if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        }
        else
        {
            if (!contains) return new(DomainStatus.NotFound);
            await using var delete = Command(scope, """
                DELETE FROM email_sender_group_members WHERE tenant_id=@tenant AND group_id=@id AND sender_id=@sender
                """, actor.TenantId, groupId);
            delete.Parameters.AddWithValue("sender",senderId);
            if (await delete.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        }
        await using var bump = Command(scope, """
            UPDATE email_sender_groups SET version=version+1 WHERE tenant_id=@tenant AND id=@id AND version=@version
            """, actor.TenantId, groupId);
        bump.Parameters.AddWithValue("version",expectedVersion);
        if (await bump.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        await AuditAsync(scope,actor,groupId,senderId,included ? "group.member_added" : "group.member_removed",ct);
        var current = await ReadAsync(scope,actor.TenantId,groupId,ct);
        if (current is null) return new(DomainStatus.Conflict);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success,current);
    }

    public async Task<SenderGroupListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null)
    {
        if (actor.TenantId == Guid.Empty || limit is < 1 or > 100) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return new(DomainStatus.Forbidden);
        await using var command = Command(scope, """
            SELECT g.id,g.name,g.enabled,g.version,ARRAY(SELECT m.sender_id FROM email_sender_group_members m
                WHERE m.tenant_id=g.tenant_id AND m.group_id=g.id ORDER BY m.sender_id), g.service_id
            FROM email_sender_groups g WHERE g.tenant_id=@tenant AND (@after IS NULL OR g.id>@after)
                AND (@service IS NULL OR g.service_id=@service)
            ORDER BY g.id LIMIT @limit
            """,actor.TenantId);
        command.Parameters.AddWithValue("service",NpgsqlDbType.Uuid,(object?)serviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("after",NpgsqlDbType.Uuid,(object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit",limit);
        var result = new List<StoredSenderGroup>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(Read(reader,actor.TenantId));
        return new(DomainStatus.Success,result);
    }

    // All reads/mutations use the same tenant-first lock; concurrent membership changes serialize.
    private static async Task<StoredSenderGroup?> ReadAsync(TenantTransaction scope, Guid tenant, Guid id, CancellationToken ct)
    {
        await using var command = Command(scope, """
            SELECT g.id,g.name,g.enabled,g.version,ARRAY(SELECT m.sender_id FROM email_sender_group_members m
                WHERE m.tenant_id=g.tenant_id AND m.group_id=g.id ORDER BY m.sender_id), g.service_id
            FROM email_sender_groups g WHERE g.tenant_id=@tenant AND g.id=@id FOR UPDATE OF g
            """,tenant,id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader,tenant) : null;
    }

    private static StoredSenderGroup Read(NpgsqlDataReader reader, Guid tenant) =>
        new(tenant,reader.GetGuid(0),reader.GetString(1),reader.GetBoolean(2),reader.GetInt64(3),reader.GetFieldValue<Guid[]>(4),
            reader.GetGuid(5));

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, Guid tenant, Guid? id=null)
    {
        var command = new NpgsqlCommand(sql,scope.Connection,scope.Transaction);
        command.Parameters.AddWithValue("tenant",tenant);
        if (id is { } value) command.Parameters.AddWithValue("id",value);
        return command;
    }

    private static async Task AuditAsync(TenantTransaction scope, MembershipActor actor, Guid id, Guid? sender, string action, CancellationToken ct)
    {
        await using var command = Command(scope, """
            INSERT INTO email_sender_group_audit(id,tenant_id,group_id,sender_id,actor_administrator_id,action)
            VALUES (@event,@tenant,@id,@sender,@actor,@action)
            """,actor.TenantId,id);
        command.Parameters.AddWithValue("event",Guid.NewGuid());
        command.Parameters.AddWithValue("sender",NpgsqlDbType.Uuid,(object?)sender ?? DBNull.Value);
        command.Parameters.AddWithValue("actor",actor.AdministratorId);
        command.Parameters.AddWithValue("action",action);
        await command.ExecuteNonQueryAsync(ct);
    }
}
