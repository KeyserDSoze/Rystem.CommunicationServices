using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>The tenant role learns about the outbox and holds only through one function.</summary>
public sealed class PostgresSendReadinessStore(TenantDatabase database) : ISendReadinessStore
{
    public async Task<SendReadinessFacts?> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_readiness(@tenant, @actor, @version)",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("version", actor.Version);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        DateTimeOffset? Time(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
        ReadinessSender? Sender(int column) => reader.IsDBNull(column) ? null
            : new(reader.GetGuid(column), reader.GetString(column + 1));
        return new(reader.GetFieldValue<DateTimeOffset>(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3),
            Time(4), reader.GetBoolean(5), Time(6), Sender(7), Sender(9), reader.GetInt32(11), Time(12),
            reader.GetBoolean(13), reader.GetBoolean(14), reader.GetBoolean(15));
    }
}
