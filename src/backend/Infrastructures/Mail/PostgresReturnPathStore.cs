using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

public sealed class PostgresReturnPathStore(NpgsqlDataSource source, bool inboundMail = false)
    : IReturnPathStore, IComplaintStore, IAsyncDisposable
{
    public PostgresReturnPathStore(string connectionString, bool inboundMail = false)
        : this(NpgsqlDataSource.Create(connectionString), inboundMail) { }

    private volatile bool validated;

    public async Task ValidateAsync(CancellationToken ct = default)
    {
        validated = false;
        await PostgresMxRoleGuard.ValidateAsync(source, inboundMail, ct);
        validated = true;
    }

    public async Task<bool> AcceptsHostAsync(string host, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT rystem_feedback_accepts(@host)");
        command.Parameters.AddWithValue("host", host);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<FeedbackRecordStatus> RecordAsync(Guid token, string host, string address, bool onlyRecipient,
        FeedbackOutcome outcome, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand(
            "SELECT rystem_feedback_record(@token,@host,@address,@only,@outcome)");
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("host", host);
        command.Parameters.AddWithValue("address", address);
        command.Parameters.AddWithValue("only", onlyRecipient);
        command.Parameters.AddWithValue("outcome", (int)outcome);
        // Its own transaction: the answer comes after the commit.
        return (FeedbackRecordStatus)(int)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<ComplaintPolicy> ReadPolicyAsync(CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT * FROM rystem_feedback_complaint_policy()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(null, [], []);
        return new(reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.GetFieldValue<string[]>(1).Select(FeedbackProvider.Parse).OfType<FeedbackProvider>().ToArray(),
            reader.GetFieldValue<string[]>(2));
    }

    public async Task<FeedbackRecordStatus> RecordComplaintAsync(ComplaintCorrelation complaint, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand(
            "SELECT rystem_feedback_complaint(@token,@host,@message,@domain,@recipients,@from,@signer)");
        command.Parameters.AddWithValue("token", NpgsqlDbType.Uuid, (object?)complaint.Token ?? DBNull.Value);
        command.Parameters.AddWithValue("host", NpgsqlDbType.Text, (object?)complaint.TokenHost ?? DBNull.Value);
        command.Parameters.AddWithValue("message", NpgsqlDbType.Uuid, (object?)complaint.MessageId ?? DBNull.Value);
        command.Parameters.AddWithValue("domain", NpgsqlDbType.Text, (object?)complaint.MessageDomain ?? DBNull.Value);
        command.Parameters.AddWithValue("recipients", complaint.Recipients.ToArray());
        command.Parameters.AddWithValue("from", NpgsqlDbType.Text, (object?)complaint.FromDomain ?? DBNull.Value);
        command.Parameters.AddWithValue("signer", complaint.Signer);
        return (FeedbackRecordStatus)(int)(await command.ExecuteScalarAsync(ct))!;
    }

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("The MX database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
