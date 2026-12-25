using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Events live for 30 days, whatever happens to their message (003-FR-021).</summary>
[Collection("DKIM signing")]
public sealed class MailEventRetentionTests : PostgresHostFixture
{
    [Fact]
    public async Task Events_are_removed_after_30_days_and_outlive_their_message()
    {
        await using var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        var old = await lab.EnqueueAsync("old", "first@example.org");
        var recent = await lab.EnqueueAsync("recent", "first@example.org");
        await lab.ExecuteAsync($"UPDATE email_events SET occurred_at=clock_timestamp()-interval '721 hours' WHERE message_id='{old}'");
        await lab.ExecuteAsync($"UPDATE email_events SET occurred_at=clock_timestamp()-interval '719 hours' WHERE message_id='{recent}'");

        await lab.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");

        Assert.Equal(recent, await lab.ScalarAsync<Guid>("SELECT message_id FROM email_events"));

        // The message goes, for example with its retention: the event stays, its counter does not.
        await lab.ExecuteAsync($"DELETE FROM email_outbox WHERE id='{recent}'");

        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_events"));
        Assert.Equal(0L, await lab.ScalarAsync<long>($"SELECT count(*) FROM email_event_sequences WHERE message_id='{recent}'"));
    }
}
