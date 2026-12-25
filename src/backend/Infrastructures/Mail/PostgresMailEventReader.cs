using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Events through a restricted function in the tenant role and its scope.</summary>
public sealed class PostgresMailEventReader(TenantDatabase database) : IMailEventReader
{
    public async Task<IReadOnlyList<MailEvent>> ReadAsync(MembershipActor actor, Guid messageId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_admin_message_events(@tenant, @actor, @version, @message)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("message", messageId);
        return await ReadAsync(command, actor.TenantId, messageId, ct);
    }

    /// <summary>The columns both event functions return.</summary>
    internal static async Task<List<MailEvent>> ReadAsync(NpgsqlCommand command, Guid tenantId, Guid messageId,
        CancellationToken ct)
    {
        var found = new List<MailEvent>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            found.Add(new(reader.GetGuid(0), MailEventTypes.Parse(reader.GetString(1))
                    ?? throw new InvalidOperationException("Unsupported mail event type."),
                reader.GetFieldValue<DateTimeOffset>(9), tenantId, messageId, reader.GetInt32(3),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(4) ? null : (TransportKind)reader.GetInt16(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
        return found;
    }
}
