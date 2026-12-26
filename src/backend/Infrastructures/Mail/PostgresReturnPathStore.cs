using Npgsql;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

public sealed class PostgresReturnPathStore(NpgsqlDataSource source, bool inboundMail = false)
    : IReturnPathStore, IAsyncDisposable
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

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("The MX database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
