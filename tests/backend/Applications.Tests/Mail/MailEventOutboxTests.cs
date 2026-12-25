using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The event outbox itself: atomic with the change, once per change, ordered per message and written only
/// by the database's own functions (003-AC-01, AC-02, 003-FR-002, FR-004).</summary>
[Collection("DKIM signing")]
public sealed class MailEventOutboxTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync() => DeliveryLab.CreateAsync(ScopedConnection, schema);

    private static string Append(DeliveryLab lab, Guid message, string key, string type = "email.relayed") =>
        $"SELECT rystem_mail_event_append('{lab.TenantId}','{type}','{message}',0,1::smallint,1,NULL::smallint,NULL,NULL,'{key}')";

    private static Task<string> SequencesAsync(DeliveryLab lab, Guid message) => lab.ScalarAsync<string>(
        $"SELECT string_agg(sequence::text,',' ORDER BY sequence) FROM email_events WHERE message_id='{message}'");

    [Fact]
    public async Task An_event_exists_exactly_when_the_change_commits()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("atomic");
        await using (var connection = await lab.Source.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using var change = new NpgsqlCommand("UPDATE email_outbox_recipients SET state='accepted'", connection, transaction);
            await change.ExecuteNonQueryAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }
        Assert.Equal("1", await SequencesAsync(lab, message));

        await lab.ExecuteAsync("UPDATE email_outbox_recipients SET state='accepted'");

        Assert.Equal("1,2", await SequencesAsync(lab, message));
    }

    [Fact]
    public async Task The_same_change_recorded_twice_is_one_event()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("dedupe");

        await lab.ExecuteAsync(Append(lab, message, "change"));
        await lab.ExecuteAsync(Append(lab, message, "change"));
        await lab.ExecuteAsync(Append(lab, message, "another"));

        // The accepted event of the enqueue is the first one; a repeated change takes no number.
        Assert.Equal("1,2,3", await SequencesAsync(lab, message));
        await Assert.ThrowsAsync<PostgresException>(() => lab.ExecuteAsync(Append(lab, message, "unknown", "email.opened")));
    }

    [Fact]
    public async Task Concurrent_changes_of_one_message_get_distinct_increasing_numbers()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("concurrent");

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => lab.ExecuteAsync(Append(lab, message, "key" + i))));

        Assert.Equal(string.Join(',', Enumerable.Range(1, 21)), await SequencesAsync(lab, message));
    }

    [Fact]
    public async Task No_runtime_role_can_write_or_read_events_on_its_own()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("rights");
        await using var worker = new NpgsqlConnection(lab.WorkerConnection);
        await worker.OpenAsync(Ct);
        foreach (var sql in new[] { Append(lab, message, "forged"), "SELECT count(*) FROM email_events",
            "SELECT count(*) FROM email_event_sequences" })
        {
            await using var command = new NpgsqlCommand(sql, worker);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }
        Assert.False(await lab.ScalarAsync<bool>("SELECT bool_or(has_function_privilege('public',p.oid,'EXECUTE')) "
            + $"FROM pg_proc p WHERE p.pronamespace='{schema}'::regnamespace AND p.proname LIKE 'rystem_mail_event%'"));
    }
}
