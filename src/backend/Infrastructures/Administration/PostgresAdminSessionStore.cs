using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresAdminSessionStore(NpgsqlDataSource dataSource) : IAdminSessionStore
{
    public async Task<bool> ReserveAttemptAsync(string bucket, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_reserve_attempt(@bucket)");
        command.Parameters.AddWithValue("bucket", bucket);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task CreateAsync(byte[] digest, Administrator admin, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_create_session(@digest, @tenant, @admin, @version)");
        command.Parameters.AddWithValue("digest", digest);
        command.Parameters.AddWithValue("tenant", admin.TenantId);
        command.Parameters.AddWithValue("admin", admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        // A concurrent credential change can make the new token unusable; the next request fails closed.
        await command.ExecuteScalarAsync(ct);
    }

    public async Task<Administrator?> FindAsync(byte[] digest, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT * FROM rystem_find_session(@digest)");
        command.Parameters.AddWithValue("digest", digest);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Administrator(reader.GetGuid(0), reader.GetGuid(1),
            reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetInt64(5), reader.GetBoolean(6)) : null;
    }

    public async Task RevokeAsync(byte[] digest, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_revoke_session(@digest)");
        command.Parameters.AddWithValue("digest", digest);
        await command.ExecuteNonQueryAsync(ct);
    }
}
