using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Sender readiness for the organization's own administrators, in the tenant role and its scope.</summary>
public sealed class PostgresSenderReadinessStore(TenantDatabase database) : ISenderReadinessStore
{
    public async Task<DirectDns?> ReadDirectDnsAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_transport_direct_dns(@tenant,@actor,@version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2))
            : null;
    }

    public async Task<IReadOnlyList<SenderReadiness>?> ListAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_transport_readiness(@tenant,@actor,@version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<SenderReadiness>();
        while (await reader.ReadAsync(ct))
        {
            // One row without a domain says that the caller may not read.
            if (reader.IsDBNull(0)) return null;
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2), reader.GetFieldValue<string[]>(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4)));
        }
        return result;
    }

    public async Task<bool> SaveAsync(MembershipActor actor, Guid domainId, IReadOnlyList<string> missing, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand(
            "SELECT rystem_transport_readiness_save(@tenant,@actor,@version,@domain,@missing)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("domain", domainId);
        command.Parameters.AddWithValue("missing", missing.ToArray());
        var saved = await command.ExecuteScalarAsync(ct) is true;
        if (saved) await scope.Transaction.CommitAsync(ct);
        return saved;
    }
}
