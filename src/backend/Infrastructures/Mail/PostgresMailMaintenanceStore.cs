using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

public sealed class PostgresMailMaintenanceStore(NpgsqlDataSource source) : IMailMaintenanceStore, IAsyncDisposable
{
    public PostgresMailMaintenanceStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(CancellationToken ct)
    {
        validated = false;
        await PostgresMailRoleGuard.ValidateMaintenanceAsync(source, ct);
        validated = true;
    }

    public async Task<int> ExpireAsync(int limit, CancellationToken ct)
    {
        await using var command = Source().CreateCommand("SELECT rystem_mail_maintain(@limit)");
        command.Parameters.AddWithValue("limit", limit);
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<PurgeableContent>> ClaimContentAsync(int limit, CancellationToken ct)
    {
        await using var command = Source().CreateCommand("SELECT * FROM rystem_mail_content_claim(@limit)");
        command.Parameters.AddWithValue("limit", limit);
        var result = new List<PurgeableContent>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(new(reader.GetGuid(0), reader.GetGuid(1)), reader.GetGuid(2)));
        return result;
    }

    public async Task<bool> ForgetContentAsync(PurgeableContent content, CancellationToken ct)
    {
        await using var command = Source().CreateCommand("SELECT rystem_mail_content_purged(@tenant, @id, @lease)");
        command.Parameters.AddWithValue("tenant", content.Key.TenantId);
        command.Parameters.AddWithValue("id", content.Key.ContentId);
        command.Parameters.AddWithValue("lease", content.Lease);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private NpgsqlDataSource Source() => validated
        ? source : throw new InvalidOperationException("The mail maintenance database role has not been validated.");

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
