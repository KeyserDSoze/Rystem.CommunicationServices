using Npgsql;
using NpgsqlTypes;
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

    public async Task<bool> CreateAsync(byte[] digest, Administrator admin, bool secondFactor, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_create_session(@digest, @tenant, @admin, @version, @verified)");
        command.Parameters.AddWithValue("verified", secondFactor);
        command.Parameters.AddWithValue("digest", digest);
        command.Parameters.AddWithValue("tenant", admin.TenantId);
        command.Parameters.AddWithValue("admin", admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<AdminSession?> FindAsync(byte[] digest, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT * FROM rystem_find_session(@digest)");
        command.Parameters.AddWithValue("digest", digest);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(new Administrator(reader.GetGuid(0), reader.GetGuid(1),
            reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetInt64(5), reader.GetBoolean(6)),
            reader.GetBoolean(7)) : null;
    }

    public async Task RevokeAsync(byte[] digest, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_revoke_session(@digest)");
        command.Parameters.AddWithValue("digest", digest);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<byte[]?> FindDeviceAsync(Guid tenantId, Guid administratorId, byte[][] digests, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_find_device(@tenant, @admin, @digests)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("admin", administratorId);
        command.Parameters.AddWithValue("digests", digests);
        return await command.ExecuteScalarAsync(ct) as byte[];
    }

    public async Task<bool> RememberDeviceAsync(byte[] digest, byte[]? replaced, Administrator admin, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_remember_device(@digest, @tenant, @admin, @version, @replaced)");
        command.Parameters.AddWithValue("digest", digest);
        command.Parameters.AddWithValue("tenant", admin.TenantId);
        command.Parameters.AddWithValue("admin", admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        command.Parameters.Add(new NpgsqlParameter("replaced", NpgsqlDbType.Bytea) { Value = (object?)replaced ?? DBNull.Value });
        return await command.ExecuteScalarAsync(ct) is true;
    }
}
