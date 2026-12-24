using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>002-AC-02 and 002-AC-03: the kind is chosen at acceptance, recorded on the message and never replaced.</summary>
[Collection("DKIM signing")]
public sealed class DeliveryEnqueueTests : PostgresHostFixture
{
    private Task<DeliveryLab> LabAsync(TransportKind? selected) => DeliveryLab.CreateAsync(ScopedConnection, schema, selected);

    [Theory]
    [InlineData("nothing selected")]
    [InlineData("platform relay disallowed")]
    [InlineData("direct")]
    public async Task Organization_without_a_usable_selection_is_refused(string state)
    {
        await using var lab = await LabAsync(state == "nothing selected" ? null
            : state == "direct" ? TransportKind.Direct : TransportKind.PlatformRelay);
        if (state == "platform relay disallowed")
            await lab.ExecuteAsync($"INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,revision) VALUES ('{lab.TenantId}',false,1)");
        // Allowing direct does not make it usable before it exists.
        if (state == "direct")
            await lab.ExecuteAsync($"INSERT INTO email_transport_policies(tenant_id,allow_direct,revision) VALUES ('{lab.TenantId}',true,1)");

        var result = await lab.SubmitAsync("refused");

        Assert.Equal(new OutboxEnqueueResult(OutboxEnqueueStatus.TransportNotConfigured), result);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT (SELECT count(*) FROM email_outbox)+(SELECT count(*) FROM email_outbox_deliveries)"));
        // No quota is used by a refused message.
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_send_key_budget"));
    }

    [Fact]
    public async Task Kind_window_and_recipients_are_recorded_and_a_replay_survives_a_later_change()
    {
        await using var lab = await LabAsync(TransportKind.PlatformRelay);
        var platform = await lab.EnqueueAsync("platform", "first@example.org", "second@example.net");
        await lab.SaveTenantRelayAsync(587, "smtp.example.com");
        await lab.ExecuteAsync("UPDATE email_transport_configurations SET retry_window_hours=2");
        var tenant = await lab.EnqueueAsync("tenant");

        Assert.Equal("1:pending:2,2:pending:1", await lab.ScalarAsync<string>("""
            SELECT string_agg(concat_ws(':',d.kind,d.state,(SELECT count(*) FROM email_outbox_recipients r WHERE r.delivery_id=d.id)),',' ORDER BY d.kind)
            FROM email_outbox_deliveries d
            """));
        Assert.True(await lab.ScalarAsync<bool>($"SELECT expires_at BETWEEN clock_timestamp()+interval '119 minutes' AND clock_timestamp()+interval '121 minutes' FROM email_outbox_deliveries WHERE message_id='{tenant}'"));
        await lab.ExecuteAsync("DELETE FROM email_transport_configurations");

        var replay = await lab.SubmitAsync("platform", "first@example.org", "second@example.net");

        Assert.Equal((OutboxEnqueueStatus.Duplicate, platform), (replay.Status, replay.MessageId!.Value));
        Assert.Equal((OutboxEnqueueStatus.TransportNotConfigured, (Guid?)null), ((await lab.SubmitAsync("new")).Status, null));
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox_deliveries"));
    }
}
