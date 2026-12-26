using Npgsql;
using Rystem.CommunicationServices.Business.Marketplace;

namespace Rystem.CommunicationServices.Infrastructures.Marketplace;

/// <summary>Read through the authentication role, before any organization is chosen.</summary>
public sealed class PostgresEntraAccountStore(NpgsqlDataSource authentication) : IEntraAccountStore
{
    public async Task<IReadOnlyList<EntraAccount>> FindAsync(Guid entraTenantId, Guid entraObjectId, CancellationToken ct)
    {
        await using var command = authentication.CreateCommand("SELECT * FROM rystem_entra_accounts($1, $2)");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = entraTenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = entraObjectId });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var found = new List<EntraAccount>();
        while (await reader.ReadAsync(ct)) found.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
        return found;
    }
}
