using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresUploadStore(NpgsqlDataSource dataSource) : IUploadStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresUploadStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct = default)
    {
        validated = false;
        await RestrictedRole.ValidateAsync(source, authSource, tenant, "Attachment upload",
            [("rystem_api_key_upload_reserve", 20), ("rystem_api_key_upload_complete", 4),
                ("rystem_api_key_upload_reject", 2), ("rystem_api_key_upload_release", 3),
                ("rystem_api_key_upload_read", 3), ("rystem_api_key_upload_delete", 3)], ct);
        validated = true;
    }

    private NpgsqlCommand Command(string sql)
    {
        if (!validated) throw new InvalidOperationException("Attachment upload database role has not been validated.");
        return source.CreateCommand(sql);
    }

    public async Task<UploadReservation> ReserveAsync(ApiKeySendFence fence, string idempotencyKey, byte[] requestSha256,
        Guid uploadId, AttachmentDescriptor file, int lifetimeHours, CancellationToken ct)
    {
        await using var command = Command("""
            SELECT * FROM rystem_api_key_upload_reserve(@tenant,@key,@sender,@domain,@address,@name,@tv,@sv,@dv,@group,@gv,
                @idempotency,@request,@upload,@type,@file,@length,@sha256,@descriptor,@lifetime)
            """);
        var parameters = command.Parameters;
        parameters.AddWithValue("tenant", fence.TenantId);
        parameters.AddWithValue("key", fence.KeyId);
        parameters.AddWithValue("sender", fence.SenderId);
        parameters.AddWithValue("domain", fence.DomainId);
        parameters.AddWithValue("address", fence.Address);
        parameters.AddWithValue("name", fence.DomainName);
        parameters.AddWithValue("tv", fence.TenantVersion);
        parameters.AddWithValue("sv", fence.SenderVersion);
        parameters.AddWithValue("dv", fence.DomainVersion);
        parameters.AddWithValue("group", NpgsqlDbType.Uuid, (object?)fence.GroupId ?? DBNull.Value);
        parameters.AddWithValue("gv", NpgsqlDbType.Bigint, (object?)fence.GroupVersion ?? DBNull.Value);
        parameters.AddWithValue("idempotency", idempotencyKey);
        parameters.AddWithValue("request", requestSha256);
        parameters.AddWithValue("upload", uploadId);
        parameters.AddWithValue("type", file.MediaType);
        parameters.AddWithValue("file", file.FileName);
        parameters.AddWithValue("length", file.Length);
        parameters.AddWithValue("sha256", file.Sha256);
        parameters.AddWithValue("descriptor", file.Digest());
        parameters.AddWithValue("lifetime", lifetimeHours);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(UploadReservationStatus.Denied);
        var status = reader.GetInt32(0) switch
        {
            1 => UploadReservationStatus.Reserved,
            2 => UploadReservationStatus.Duplicate,
            3 => UploadReservationStatus.Conflict,
            4 => UploadReservationStatus.InProgress,
            5 => UploadReservationStatus.Disabled,
            6 => UploadReservationStatus.TooLarge,
            7 => UploadReservationStatus.QuotaExceeded,
            9 => UploadReservationStatus.Infected,
            _ => UploadReservationStatus.Denied
        };
        if (status is not (UploadReservationStatus.Reserved or UploadReservationStatus.Duplicate)) return new(status);
        return new(status, new(reader.GetGuid(1), State(reader.GetString(2)), reader.GetInt64(5), reader.GetString(6),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4)), reader.GetBoolean(7));
    }

    public async Task<bool> CompleteAsync(Guid tenantId, Guid uploadId, byte[] envelope, bool scanned, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_api_key_upload_complete(@tenant,@upload,@envelope,@verdict)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("upload", uploadId);
        command.Parameters.AddWithValue("envelope", envelope);
        command.Parameters.AddWithValue("verdict", scanned ? "clean" : "not_scanned");
        return await command.ExecuteScalarAsync(ct) is 1;
    }

    public async Task RejectInfectedAsync(Guid tenantId, Guid uploadId, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_api_key_upload_reject(@tenant,@upload)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("upload", uploadId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ReleaseAsync(Guid tenantId, Guid uploadId, bool objectRemoved, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_api_key_upload_release(@tenant,@upload,@removed)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("upload", uploadId);
        command.Parameters.AddWithValue("removed", objectRemoved);
        return await command.ExecuteScalarAsync(ct) is 1;
    }

    public async Task<StagedUpload?> ReadAsync(Guid tenantId, Guid keyId, Guid uploadId, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_api_key_upload_read(@tenant,@key,@upload)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("key", keyId);
        command.Parameters.AddWithValue("upload", uploadId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(uploadId, State(reader.GetString(0)), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4))
            : null;
    }

    public async Task<bool> DeleteAsync(Guid tenantId, Guid keyId, Guid uploadId, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_api_key_upload_delete(@tenant,@key,@upload)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("key", keyId);
        command.Parameters.AddWithValue("upload", uploadId);
        return await command.ExecuteScalarAsync(ct) is 1;
    }

    private static UploadState State(string state) => state switch
    {
        "receiving" => UploadState.Receiving,
        "ready" => UploadState.Ready,
        "rejected" => UploadState.Rejected,
        "deleted" => UploadState.Deleted,
        "expired" => UploadState.Expired,
        _ => throw new InvalidOperationException("Unsupported upload state.")
    };

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
