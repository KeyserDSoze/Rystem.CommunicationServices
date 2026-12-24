using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

/// <summary>The authentication role reaches the second factor only through these functions.</summary>
public sealed class PostgresMfaStore(NpgsqlDataSource dataSource) : IMfaStore
{
    public async Task<MfaFactor?> FindAsync(Guid tenantId, Guid administratorId, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_mfa_read(@tenant, @admin)", tenantId, administratorId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0),
            reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1), reader.GetInt32(2), reader.GetBoolean(3)) : null;
    }

    public async Task<bool> StartAsync(Administrator admin, byte[] protectedSecret, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_mfa_start(@tenant, @admin, @version, @secret)", admin.TenantId, admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        command.Parameters.AddWithValue("secret", protectedSecret);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<bool> ConfirmAsync(Administrator admin, byte[] protectedSecret, long step, byte[][] recoveryDigests,
        CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_mfa_confirm(@tenant, @admin, @version, @secret, @step, @digests)",
            admin.TenantId, admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        command.Parameters.AddWithValue("secret", protectedSecret);
        command.Parameters.AddWithValue("step", step);
        command.Parameters.AddWithValue("digests", NpgsqlDbType.Array | NpgsqlDbType.Bytea, recoveryDigests);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<bool> UseStepAsync(Guid tenantId, Guid administratorId, byte[] protectedSecret, long step, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_mfa_use_step(@tenant, @admin, @secret, @step)", tenantId, administratorId);
        command.Parameters.AddWithValue("secret", protectedSecret);
        command.Parameters.AddWithValue("step", step);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<bool> UseRecoveryCodeAsync(Guid tenantId, Guid administratorId, byte[] digest, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_mfa_use_recovery(@tenant, @admin, @digest)", tenantId, administratorId);
        command.Parameters.AddWithValue("digest", digest);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task RecordFailureAsync(Guid tenantId, Guid administratorId, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_mfa_failed(@tenant, @admin)", tenantId, administratorId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ReplaceRecoveryCodesAsync(Administrator admin, byte[][] digests, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_mfa_recovery_codes(@tenant, @admin, @version, @digests)",
            admin.TenantId, admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        command.Parameters.AddWithValue("digests", NpgsqlDbType.Array | NpgsqlDbType.Bytea, digests);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private NpgsqlCommand Command(string sql, Guid tenantId, Guid administratorId)
    {
        var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("admin", administratorId);
        return command;
    }
}
