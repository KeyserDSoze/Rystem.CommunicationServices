using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public enum ServiceAreaState { Open, Unknown, Archived }

/// <summary>Where a new item of an organization goes (014).</summary>
public static class ServiceAreas
{
    /// <summary>Raised by the database when something new is added to an archived service.</summary>
    public const string Archived = "RY410";

    /// <summary>Whether the named service can take something new. Without a name the database chooses the first one,
    /// which is always open. The service stays as it is until the transaction ends.</summary>
    public static async Task<ServiceAreaState> StateAsync(TenantTransaction scope, Guid tenantId, Guid? serviceId,
        CancellationToken ct)
    {
        if (serviceId is not { } id) return ServiceAreaState.Open;
        await using var command = new NpgsqlCommand(
            "SELECT archived_at IS NOT NULL FROM organization_services WHERE tenant_id = @tenant AND id = @id FOR SHARE",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(ct) switch
        {
            false => ServiceAreaState.Open,
            true => ServiceAreaState.Archived,
            _ => ServiceAreaState.Unknown
        };
    }
}
