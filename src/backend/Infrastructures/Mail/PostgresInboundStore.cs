using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The inbound functions of migration 063 on the listener's role (PostgresMx), which reads no table.</summary>
public sealed class PostgresInboundStore(NpgsqlDataSource source) : IInboundStore, IAsyncDisposable
{
    public PostgresInboundStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }

    public async Task<RecipientResolution> ResolveAsync(string address, CancellationToken ct)
    {
        // Quoted local parts and other forms are never mailboxes here.
        if (RecipientAddress.TryParse(address) is not { } parsed) return new(RecipientStatus.Unknown, default, []);
        await using var command = source.CreateCommand("SELECT status, tenant, mailboxes FROM rystem_mail_resolve($1)");
        command.Parameters.AddWithValue(parsed.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("No resolution.");
        return new((RecipientStatus)reader.GetInt32(0), reader.IsDBNull(1) ? default : reader.GetGuid(1),
            reader.IsDBNull(2) ? [] : reader.GetFieldValue<Guid[]>(2));
    }

    public async Task<InboundPolicy> ReadPolicyAsync(Guid tenantId, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_mail_policy($1)::text");
        command.Parameters.AddWithValue(tenantId);
        using var policy = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);
        var root = policy.RootElement;
        string[] List(string name) => root.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();
        return new(root.GetProperty("scan").GetBoolean(), root.GetProperty("maxBytes").GetInt64(),
            root.GetProperty("rejectToJunk").GetBoolean(), List("allowed"), List("blocked"));
    }

    public async Task<ContentReservation> ReserveAsync(Guid tenantId, Guid contentId, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_mail_reserve($1, $2)");
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.AddWithValue(contentId);
        return await command.ExecuteScalarAsync(ct) switch
        {
            0 => ContentReservation.Reserved, 1 => ContentReservation.RateLimited, _ => ContentReservation.Unavailable
        };
    }

    public async Task<bool> DeliverAsync(ContentReference content, IReadOnlyCollection<string> recipients, Stream message,
        InboundFiling filing, CancellationToken ct)
    {
        var addresses = recipients.Select(x => RecipientAddress.TryParse(x)?.Value).OfType<string>().Distinct().ToArray();
        if (addresses.Length == 0 || addresses.Length < recipients.Select(x => x.ToLowerInvariant()).Distinct().Count())
            return false;
        var metadata = JsonNode.Parse((await MailMetadata.ReadAsync(message, ct)).ToJson())!;
        (metadata["junk"], metadata["scanned"]) = (filing.Junk, filing.Scanned);
        (metadata["spf"], metadata["dkim"], metadata["dmarc"]) = (filing.Spf, filing.Dkim, filing.Dmarc);
        await using var command = source.CreateCommand("SELECT rystem_mail_deliver($1, $2, $3, $4, $5, $6, $7)");
        command.Parameters.AddWithValue(content.Key.TenantId);
        command.Parameters.AddWithValue(content.Key.ContentId);
        command.Parameters.AddWithValue(content.Length);
        command.Parameters.AddWithValue(content.Sha256);
        command.Parameters.AddWithValue(content.Envelope);
        command.Parameters.AddWithValue(addresses);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, metadata.ToJsonString());
        return await command.ExecuteScalarAsync(ct) is 0;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
