using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>PostgresMailSubmit: five functions, no table (008-FR-030).</summary>
public sealed class PostgresSubmissionStore(NpgsqlDataSource source) : ISubmissionStore, IAsyncDisposable
{
    public PostgresSubmissionStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }

    public Task ValidateAsync(CancellationToken ct) => PostgresMailRoleGuard.ValidateSubmitAsync(source, ct);

    public async Task<SubmissionCheck> CheckAsync(Guid tenantId, Guid principalId, string from,
        IReadOnlyList<string> recipients, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_submit_check($1, $2, $3, $4)");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = principalId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = from });
        command.Parameters.Add(Addresses(recipients));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(SubmissionStatus.Unavailable);
        return new(Status(reader.GetInt32(0)), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public async Task<SubmissionStatus> FitsAsync(Guid tenantId, int recipients, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_submit_fits($1, $2)");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = recipients });
        return await command.ExecuteScalarAsync(ct) is int status ? Status(status) : SubmissionStatus.Unavailable;
    }

    public async Task ContentRefusedAsync(Guid tenantId, Guid principalId, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_submit_content_refused($1, $2)");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = principalId });
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<Guid?> ReserveContentAsync(Guid tenantId, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_submit_reserve($1)");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenantId });
        return await command.ExecuteScalarAsync(ct) as Guid?;
    }

    public async Task<(SubmissionStatus Status, Guid? MessageId)> EnqueueAsync(Guid tenantId, Guid principalId,
        StoredSubmission message, CancellationToken ct)
    {
        // One batch is one transaction: the setting holds for the acceptance only.
        await using var batch = source.CreateBatch();
        if (message.NotJudged)
            batch.BatchCommands.Add(new("SELECT set_config('rystem.content_unchecked', 'true', true)"));
        var command = new NpgsqlBatchCommand("SELECT * FROM rystem_submit_enqueue($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)");
        batch.BatchCommands.Add(command);
        var roles = message.Recipients;
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = principalId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = message.From });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = message.ContentId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = message.Length });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = message.Sha256 });
        command.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = message.Envelope });
        command.Parameters.Add(Addresses([.. roles.To, .. roles.Cc, .. roles.Bcc]));
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = roles.To.Count });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = roles.Cc.Count });
        NpgsqlDataReader? opened = null;
        try
        {
            opened = await batch.ExecuteReaderAsync(ct);
            if (message.NotJudged) await ContentSql.PassSettingsAsync(opened, ct);
        }
        catch (PostgresException ex) when (SendingSql.Refusal(ex) is { } refusal)
        {
            return (refusal.Reason switch
            {
                SendingRefusalReason.Paused => SubmissionStatus.SendingPaused,
                SendingRefusalReason.Limit => SubmissionStatus.SendingLimit,
                _ => SubmissionStatus.TooManyRecipients
            }, null);
        }
        await using var reader = opened;
        if (!await reader.ReadAsync(ct)) return (SubmissionStatus.Unavailable, null);
        return (Status(reader.GetInt32(0)), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();

    private static NpgsqlParameter Addresses(IReadOnlyList<string> values) =>
        new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    private static SubmissionStatus Status(int value) =>
        value is >= (int)SubmissionStatus.Accepted and <= (int)SubmissionStatus.DomainNotReady
            or >= (int)SubmissionStatus.SubscriptionInactive and <= (int)SubmissionStatus.TooManyRecipients
            ? (SubmissionStatus)value : SubmissionStatus.Unavailable;
}
