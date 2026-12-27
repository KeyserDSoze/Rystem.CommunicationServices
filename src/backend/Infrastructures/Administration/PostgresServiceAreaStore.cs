using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

/// <summary>Services under row-level security. A change locks the organization first, so it cannot race the creation
/// of what goes into a service or the acceptance of its mail.</summary>
public sealed class PostgresServiceAreaStore(TenantDatabase database) : IServiceAreaStore
{
    private const int MaximumServices = 50;
    private const string Query = """
        SELECT s.id, s.name, s.is_default, s.archived_at IS NOT NULL, s.version,
            (SELECT count(*) FROM email_domains d WHERE d.tenant_id = s.tenant_id AND d.service_id = s.id AND NOT d.retired),
            (SELECT count(*) FROM email_senders x WHERE x.tenant_id = s.tenant_id AND x.service_id = s.id),
            (SELECT count(*) FROM email_api_keys k WHERE k.tenant_id = s.tenant_id AND k.service_id = s.id
                AND k.revoked_at IS NULL AND k.expires_at > statement_timestamp()),
            (SELECT count(*) FROM mail_mailboxes m WHERE m.tenant_id = s.tenant_id AND m.service_id = s.id
                AND m.deleted_at IS NULL)
        FROM organization_services s WHERE s.tenant_id = @tenant
        """;

    public async Task<IReadOnlyList<ServiceArea>> ListAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = Command(scope, $"{Query} ORDER BY s.is_default DESC, s.created_at, s.id", tenantId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var services = new List<ServiceArea>();
        while (await reader.ReadAsync(ct)) services.Add(Read(reader));
        return services;
    }

    public async Task<ServiceAreaResult> CreateAsync(MembershipActor actor, Guid id, string name, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(ServiceAreaStatus.Forbidden);
        await using var count = Command(scope, "SELECT count(*) FROM organization_services WHERE tenant_id = @tenant",
            actor.TenantId);
        if ((long)(await count.ExecuteScalarAsync(ct))! >= MaximumServices) return new(ServiceAreaStatus.LimitReached);
        await using var insert = Command(scope, """
            INSERT INTO organization_services(tenant_id, id, name) VALUES (@tenant, @id, @name) ON CONFLICT DO NOTHING
            """, actor.TenantId, id);
        insert.Parameters.AddWithValue("name", name);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(ServiceAreaStatus.AlreadyExists);
        return await CommitAsync(scope, actor, id, "service.created", ct);
    }

    public Task<ServiceAreaResult> RenameAsync(MembershipActor actor, Guid id, string name, long version,
        CancellationToken ct) => ChangeAsync(actor, id, version, "service.renamed", current => current.Name == name
        ? null : ("UPDATE organization_services SET name = @name, version = version + 1 WHERE tenant_id = @tenant AND id = @id",
            name), ct);

    public Task<ServiceAreaResult> SetArchivedAsync(MembershipActor actor, Guid id, bool archived, long version,
        CancellationToken ct) => ChangeAsync(actor, id, version, archived ? "service.archived" : "service.restored",
        current => current.Archived == archived ? null : ($"""
            UPDATE organization_services SET archived_at = {(archived ? "clock_timestamp()" : "NULL")}, version = version + 1
            WHERE tenant_id = @tenant AND id = @id
            """, null), ct, archived);

    private async Task<ServiceAreaResult> ChangeAsync(MembershipActor actor, Guid id, long version, string action,
        Func<ServiceArea, (string Sql, string? Name)?> change, CancellationToken ct, bool archiving = false)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(ServiceAreaStatus.Forbidden);
        if (await ReadAsync(scope, actor.TenantId, id, ct) is not { } current) return new(ServiceAreaStatus.NotFound);
        if (current.Version != version) return new(ServiceAreaStatus.VersionConflict);
        if (archiving && current.IsDefault) return new(ServiceAreaStatus.Conflict);
        if (change(current) is not { } statement) return new(ServiceAreaStatus.Success, current);
        await using var update = Command(scope, statement.Sql, actor.TenantId, id);
        if (statement.Name is { } name) update.Parameters.AddWithValue("name", name);
        try { await update.ExecuteNonQueryAsync(ct); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        { return new(ServiceAreaStatus.AlreadyExists); }
        return await CommitAsync(scope, actor, id, action, ct);
    }

    private static async Task<ServiceAreaResult> CommitAsync(TenantTransaction scope, MembershipActor actor, Guid id,
        string action, CancellationToken ct)
    {
        await using var audit = Command(scope, """
            INSERT INTO organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action, service_id)
            VALUES (gen_random_uuid(), @tenant, @tenant, @actor, @action, @id)
            """, actor.TenantId, id);
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        audit.Parameters.AddWithValue("action", action);
        await audit.ExecuteNonQueryAsync(ct);
        var service = await ReadAsync(scope, actor.TenantId, id, ct);
        await scope.Transaction.CommitAsync(ct);
        return new(ServiceAreaStatus.Success, service);
    }

    private static async Task<ServiceArea?> ReadAsync(TenantTransaction scope, Guid tenant, Guid id, CancellationToken ct)
    {
        await using var command = Command(scope, $"{Query} AND s.id = @id", tenant, id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    private static ServiceArea Read(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1),
        reader.GetBoolean(2), reader.GetBoolean(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
        reader.GetInt64(7), reader.GetInt64(8));

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, Guid tenant, Guid? id = null)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        if (id is { } value) command.Parameters.AddWithValue("id", value);
        return command;
    }
}
