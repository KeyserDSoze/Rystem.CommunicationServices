using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>Platform changes go through security-definer functions; an organization only reads its own assignments.</summary>
public sealed class PostgresDnsZoneGrantStore(NpgsqlDataSource source, TenantDatabase database) : IDnsZoneGrantStore, IDnsZoneGrants
{
    public async Task<bool> IsAssignedAsync(Guid tenantId, string zoneResource, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM email_dns_zone_grants
                WHERE tenant_id = @tenant AND lower(zone_resource) = lower(@resource) AND revoked_at IS NULL)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("resource", zoneResource);
        var assigned = (bool)(await command.ExecuteScalarAsync(ct))!;
        await scope.Transaction.CommitAsync(ct);
        return assigned;
    }

    public async Task<(DnsGrantOutcome Outcome, IReadOnlyList<DnsZoneGrant>? Grants)> ListAsync(MembershipActor actor,
        CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_platform_dns_grant_list(@tenant, @actor, @version)", actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var grants = new List<DnsZoneGrant>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetInt32(0) != 0) return (DnsGrantOutcome.Forbidden, null);
            if (reader.IsDBNull(1)) continue;
            grants.Add(new(reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7)));
        }
        return (DnsGrantOutcome.Success, grants);
    }

    public async Task<DnsGrantOutcome> CreateAsync(MembershipActor actor, Guid id, Guid organizationId, DnsZoneReference zone,
        CancellationToken ct)
    {
        await using var command = Command(
            "SELECT rystem_platform_dns_grant_create(@tenant, @actor, @version, @id, @organization, @resource, @zone)", actor);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("organization", organizationId);
        command.Parameters.AddWithValue("resource", zone.Resource);
        command.Parameters.AddWithValue("zone", zone.ZoneName);
        return Outcome((int)(await command.ExecuteScalarAsync(ct))!);
    }

    public async Task<DnsGrantOutcome> RevokeAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_platform_dns_grant_revoke(@tenant, @actor, @version, @id)", actor);
        command.Parameters.AddWithValue("id", id);
        return Outcome((int)(await command.ExecuteScalarAsync(ct))!);
    }

    private NpgsqlCommand Command(string sql, MembershipActor actor)
    {
        var command = source.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("version", actor.Version);
        return command;
    }

    private static DnsGrantOutcome Outcome(int status) => status switch
    {
        0 => DnsGrantOutcome.Success,
        1 => DnsGrantOutcome.Forbidden,
        2 => DnsGrantOutcome.AlreadyAssigned,
        7 => DnsGrantOutcome.NotFound,
        _ => DnsGrantOutcome.Invalid
    };
}
