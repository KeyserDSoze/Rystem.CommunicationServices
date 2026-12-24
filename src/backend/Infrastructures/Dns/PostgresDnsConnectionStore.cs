using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

public sealed class PostgresDnsConnectionStore(TenantDatabase database) : IDnsConnectionStore
{
    public const int ProviderCallsPerMinute = 30;
    private const int MaximumConnections = 100;
    private const string Columns = "id, provider, credential_kind, zone_resource, zone_name, record_types, directory_id, " +
        "application_id, status, last_check, checked_at, created_at, revoked_at, secret_key_id, secret_envelope";

    public async Task<(DomainStatus Status, IReadOnlyList<string>? Domains)> BeginAsync(MembershipActor actor, int calls,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        if (calls > 0)
        {
            // The window restarts after a minute; a refused call is not counted.
            await using var reserve = Command(scope, """
                INSERT INTO email_dns_provider_budget AS budget(tenant_id, started_at, calls)
                VALUES (@tenant, clock_timestamp(), @calls)
                ON CONFLICT (tenant_id) DO UPDATE SET
                    started_at = CASE WHEN budget.started_at <= clock_timestamp() - interval '1 minute'
                        THEN clock_timestamp() ELSE budget.started_at END,
                    calls = CASE WHEN budget.started_at <= clock_timestamp() - interval '1 minute'
                        THEN @calls ELSE budget.calls + @calls END
                WHERE budget.started_at <= clock_timestamp() - interval '1 minute' OR budget.calls + @calls <= @maximum
                """, actor.TenantId);
            reserve.Parameters.AddWithValue("calls", calls);
            reserve.Parameters.AddWithValue("maximum", ProviderCallsPerMinute);
            if (await reserve.ExecuteNonQueryAsync(ct) != 1) return (DomainStatus.Throttled, null);
        }
        var domains = new List<string>();
        await using (var command = Command(scope,
            "SELECT name FROM email_domains WHERE tenant_id = @tenant AND NOT retired ORDER BY name LIMIT 100", actor.TenantId))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) domains.Add(reader.GetString(0));
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, domains);
    }

    public async Task<(DomainStatus Status, IReadOnlyList<DnsConnection>? Connections)> ListAsync(MembershipActor actor,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var items = new List<DnsConnection>();
        // Active connections first, then the most recent history.
        await using (var command = Command(scope, $"SELECT {Columns} FROM email_dns_connections WHERE tenant_id = @tenant " +
            $"ORDER BY (status = 'revoked'), created_at DESC, id LIMIT {MaximumConnections}", actor.TenantId))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) items.Add(Read(reader, actor.TenantId).Connection);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, items);
    }

    public async Task<(DomainStatus Status, DnsStoredConnection? Stored)> ReadAsync(MembershipActor actor, Guid id,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var stored = await FindAsync(scope, actor.TenantId, id, false, ct);
        await scope.Transaction.CommitAsync(ct);
        return stored is null ? (DomainStatus.NotFound, null) : (DomainStatus.Success, stored);
    }

    public async Task<DomainStatus> CreateAsync(MembershipActor actor, DnsStoredConnection stored, string consentVersion,
        CancellationToken ct)
    {
        var item = stored.Connection;
        if (item.TenantId != actor.TenantId) return DomainStatus.Forbidden;
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        await using (var count = Command(scope, "SELECT count(*) FROM email_dns_connections WHERE tenant_id = @tenant", actor.TenantId))
            // Revoked rows are history; bound them until retention removes them.
            if ((long)(await count.ExecuteScalarAsync(ct))! >= 1000) return DomainStatus.Conflict;
        await using var insert = Command(scope, """
            INSERT INTO email_dns_connections(tenant_id, id, provider, credential_kind, zone_resource, zone_name, record_types,
                directory_id, application_id, secret_key_id, secret_envelope, status, last_check, checked_at)
            VALUES (@tenant, @id, @provider, @kind, @resource, @zone, @types, @directory, @application, @key, @envelope,
                @status, @check, clock_timestamp())
            ON CONFLICT (tenant_id, zone_name) WHERE status <> 'revoked' DO NOTHING
            """, actor.TenantId);
        insert.Parameters.AddWithValue("id", item.Id);
        insert.Parameters.AddWithValue("provider", (short)item.Provider);
        insert.Parameters.AddWithValue("kind", (short)item.Credential);
        insert.Parameters.AddWithValue("resource", item.ZoneResource);
        insert.Parameters.AddWithValue("zone", item.ZoneName);
        insert.Parameters.AddWithValue("types", Types(item.Types));
        insert.Parameters.AddWithValue("directory", NpgsqlDbType.Uuid, (object?)item.DirectoryId ?? DBNull.Value);
        insert.Parameters.AddWithValue("application", NpgsqlDbType.Uuid, (object?)item.ApplicationId ?? DBNull.Value);
        Secret(insert, stored.Secret);
        insert.Parameters.AddWithValue("status", Code(item.Status));
        insert.Parameters.AddWithValue("check", NpgsqlDbType.Text, item.LastCheck is { } check ? Code(check) : DBNull.Value);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return DomainStatus.Conflict;
        await using var consent = Command(scope, """
            INSERT INTO email_dns_consents(tenant_id, connection_id, actor_administrator_id, consent_version, provider,
                zone_resource, record_types)
            VALUES (@tenant, @id, @actor, @version, @provider, @resource, @types)
            """, actor.TenantId);
        consent.Parameters.AddWithValue("id", item.Id);
        consent.Parameters.AddWithValue("actor", actor.AdministratorId);
        consent.Parameters.AddWithValue("version", consentVersion);
        consent.Parameters.AddWithValue("provider", (short)item.Provider);
        consent.Parameters.AddWithValue("resource", item.ZoneResource);
        consent.Parameters.AddWithValue("types", Types(item.Types));
        await consent.ExecuteNonQueryAsync(ct);
        await AuditAsync(scope, actor, item.Id, "connection.created", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    public async Task<DomainStatus> SaveCheckAsync(MembershipActor actor, Guid id, DnsConnectionStatus status,
        DnsProviderStatus check, ProtectedCredential? replacement, CancellationToken ct)
    {
        if (status == DnsConnectionStatus.Revoked) return DomainStatus.Invalid;
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        if (await FindAsync(scope, actor.TenantId, id, true, ct) is not { } stored) return DomainStatus.NotFound;
        // Revoked while the provider was answering.
        if (stored.Connection.Status == DnsConnectionStatus.Revoked) return DomainStatus.Conflict;
        await using var save = Command(scope, """
            UPDATE email_dns_connections SET status = @status, last_check = @check, checked_at = clock_timestamp(),
                secret_key_id = COALESCE(@key, secret_key_id), secret_envelope = COALESCE(@envelope, secret_envelope)
            WHERE tenant_id = @tenant AND id = @id
            """, actor.TenantId);
        save.Parameters.AddWithValue("id", id);
        save.Parameters.AddWithValue("status", Code(status));
        save.Parameters.AddWithValue("check", Code(check));
        Secret(save, replacement);
        await save.ExecuteNonQueryAsync(ct);
        await AuditAsync(scope, actor, id, replacement is null ? "connection.checked" : "connection.credential_replaced", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    public async Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        if (await FindAsync(scope, actor.TenantId, id, true, ct) is not { } stored) return DomainStatus.NotFound;
        if (stored.Connection.Status == DnsConnectionStatus.Revoked) return DomainStatus.Success;
        await using var revoke = Command(scope, """
            UPDATE email_dns_connections SET status = 'revoked', revoked_at = clock_timestamp(),
                secret_key_id = NULL, secret_envelope = NULL
            WHERE tenant_id = @tenant AND id = @id
            """, actor.TenantId);
        revoke.Parameters.AddWithValue("id", id);
        await revoke.ExecuteNonQueryAsync(ct);
        await using var cancel = Command(scope, """
            UPDATE email_dns_operations SET state = 'cancelled', completed_at = clock_timestamp()
            WHERE tenant_id = @tenant AND connection_id = @id AND state = 'pending'
            """, actor.TenantId);
        cancel.Parameters.AddWithValue("id", id);
        await cancel.ExecuteNonQueryAsync(ct);
        await AuditAsync(scope, actor, id, "connection.revoked", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    private static async Task<DnsStoredConnection?> FindAsync(TenantTransaction scope, Guid tenant, Guid id, bool update,
        CancellationToken ct)
    {
        await using var command = Command(scope, $"SELECT {Columns} FROM email_dns_connections WHERE tenant_id = @tenant AND id = @id" +
            (update ? " FOR UPDATE" : ""), tenant);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader, tenant) : null;
    }

    private static DnsStoredConnection Read(NpgsqlDataReader reader, Guid tenant) => new(
        new(tenant, reader.GetGuid(0), (DnsProviderKind)reader.GetInt16(1), (DnsCredentialKind)reader.GetInt16(2),
            reader.GetString(3), reader.GetString(4),
            reader.GetFieldValue<string[]>(5).Select(x => Enum.Parse<DnsRecordType>(x, true)).ToArray(),
            reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.IsDBNull(7) ? null : reader.GetGuid(7),
            Parse<DnsConnectionStatus>(reader.GetString(8)),
            reader.IsDBNull(9) ? null : Parse<DnsProviderStatus>(reader.GetString(9)),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10), reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12)),
        reader.IsDBNull(13) ? null : new(reader.GetString(13), reader.GetFieldValue<byte[]>(14)));

    private static string Code<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
    private static T Parse<T>(string value) where T : struct, Enum => Enum.Parse<T>(value.Replace("_", ""), true);
    private static string[] Types(IReadOnlyList<DnsRecordType> types) => types.Select(x => x.ToString().ToUpperInvariant()).ToArray();

    private static void Secret(NpgsqlCommand command, ProtectedCredential? secret)
    {
        command.Parameters.AddWithValue("key", NpgsqlDbType.Text, (object?)secret?.KeyId ?? DBNull.Value);
        command.Parameters.AddWithValue("envelope", NpgsqlDbType.Bytea, (object?)secret?.Envelope ?? DBNull.Value);
    }

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, Guid tenant)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        return command;
    }

    private static async Task AuditAsync(TenantTransaction scope, MembershipActor actor, Guid subject, string action,
        CancellationToken ct)
    {
        await using var audit = Command(scope, """
            INSERT INTO email_dns_audit(tenant_id, subject_id, actor_tenant_id, actor_administrator_id, action)
            VALUES (@tenant, @subject, @tenant, @actor, @action)
            """, actor.TenantId);
        audit.Parameters.AddWithValue("subject", subject);
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        audit.Parameters.AddWithValue("action", action);
        await audit.ExecuteNonQueryAsync(ct);
    }
}
