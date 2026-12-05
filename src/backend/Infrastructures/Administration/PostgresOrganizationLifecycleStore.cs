using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresOrganizationLifecycleStore(NpgsqlDataSource dataSource) : IOrganizationLifecycleStore
{
    public async Task<IReadOnlyList<OrganizationStatus>> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var command = dataSource.CreateCommand("SELECT * FROM rystem_list_organizations(@tenant, @actor, @version, @after, @limit)");
        AddActor(command, actor);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var organizations = new List<OrganizationStatus>();
        while (await reader.ReadAsync(ct))
            organizations.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(3)));
        return organizations;
    }

    public async Task<OrganizationLifecycleStatus> SetActiveAsync(MembershipActor actor, Guid target, bool active, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_set_organization_active(@tenant, @actor, @version, @target, @active)");
        AddActor(command, actor);
        command.Parameters.AddWithValue("target", target);
        command.Parameters.AddWithValue("active", active);
        return (await command.ExecuteScalarAsync(ct)) switch
        {
            0 => OrganizationLifecycleStatus.Success,
            2 => OrganizationLifecycleStatus.NotFound,
            3 => OrganizationLifecycleStatus.Conflict,
            _ => OrganizationLifecycleStatus.Forbidden
        };
    }

    private static void AddActor(NpgsqlCommand command, MembershipActor actor)
    {
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("version", actor.Version);
    }
}
