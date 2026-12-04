using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresAdminSessionStore(NpgsqlDataSource dataSource) : IAdminSessionStore
{
    public async Task<bool> ReserveAttemptAsync(string bucket, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO admin_attempt_windows(bucket, started_at, attempts)
            VALUES (@bucket, statement_timestamp(), 1)
            ON CONFLICT (bucket) DO UPDATE SET
                started_at = CASE WHEN admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                                  THEN statement_timestamp() ELSE admin_attempt_windows.started_at END,
                attempts = CASE WHEN admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                                THEN 1 ELSE admin_attempt_windows.attempts + 1 END
            WHERE admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                OR admin_attempt_windows.attempts < 5
            RETURNING attempts
            """);
        command.Parameters.AddWithValue("bucket", bucket);
        return await command.ExecuteScalarAsync(ct) is int;
    }

    public async Task CreateAsync(byte[] digest, Administrator admin, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var cleanup = new NpgsqlCommand("DELETE FROM admin_sessions WHERE expires_at <= now()", connection, transaction))
            await cleanup.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand("""
            INSERT INTO admin_sessions(token_digest, tenant_id, administrator_id, credential_version, expires_at)
            VALUES (@digest, @tenant, @admin, @version, now() + interval '8 hours')
            """, connection, transaction);
        command.Parameters.AddWithValue("digest", digest);
        command.Parameters.AddWithValue("tenant", admin.TenantId);
        command.Parameters.AddWithValue("admin", admin.Id);
        command.Parameters.AddWithValue("version", admin.Version);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<Administrator?> FindAsync(byte[] digest, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap
            FROM admin_sessions s JOIN administrators a
                ON a.tenant_id = s.tenant_id AND a.id = s.administrator_id AND a.version = s.credential_version
            WHERE s.token_digest = @digest AND s.expires_at > now() AND a.enabled
            """);
        command.Parameters.AddWithValue("digest", digest);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Administrator(reader.GetGuid(0), reader.GetGuid(1),
            reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetInt64(5), reader.GetBoolean(6)) : null;
    }

    public async Task RevokeAsync(byte[] digest, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("DELETE FROM admin_sessions WHERE token_digest = @digest");
        command.Parameters.AddWithValue("digest", digest);
        await command.ExecuteNonQueryAsync(ct);
    }
}
