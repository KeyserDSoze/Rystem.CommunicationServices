using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Authentication;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The identity providers of the organization behind a domain, read by both the mail roles and the mail
/// settings page.</summary>
internal static class PostgresTokenDirectory
{
    public static async Task<IReadOnlyList<(TokenProvider Rules, string Name, bool LinkByEmail)>> ProvidersAsync(
        NpgsqlDataSource source, string domain, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_mail_identity_providers($1)");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = domain });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<(TokenProvider, string, bool)>();
        while (await reader.ReadAsync(ct))
            result.Add((new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<string[]>(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetFieldValue<string[]>(7)),
                reader.GetString(2), reader.GetBoolean(8)));
        return result;
    }
}
