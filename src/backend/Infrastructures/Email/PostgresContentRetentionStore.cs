using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresContentRetentionStore(NpgsqlDataSource dataSource) : IContentRetentionStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresContentRetentionStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct = default)
    {
        validated = false;
        await RestrictedRole.ValidateAsync(source, authSource, tenant, "Content retention",
            [("rystem_content_retention_claim", 1), ("rystem_content_retention_confirm", 2)], ct);
        validated = true;
    }

    public async Task<IReadOnlyList<ContentKey>> ClaimAsync(int batch, CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Content retention database role has not been validated.");
        await using var command = source.CreateCommand("SELECT * FROM rystem_content_retention_claim(@batch)");
        command.Parameters.AddWithValue("batch", batch);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var claimed = new List<ContentKey>();
        while (await reader.ReadAsync(ct)) claimed.Add(new(reader.GetGuid(0), reader.GetGuid(1)));
        return claimed;
    }

    public async Task ConfirmAsync(ContentKey key, CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Content retention database role has not been validated.");
        await using var command = source.CreateCommand("SELECT rystem_content_retention_confirm(@tenant,@upload)");
        command.Parameters.AddWithValue("tenant", key.TenantId);
        command.Parameters.AddWithValue("upload", key.ContentId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
