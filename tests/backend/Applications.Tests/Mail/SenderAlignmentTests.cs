using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The envelope sender of each relay return-path mode, the header set and what DKIM covers, and reports
/// coming back to an aligned relay (002-FR-031, FR-037, FR-039, FR-042, AC-24).</summary>
public sealed class SenderAlignmentTests : PostgresHostFixture
{
    private const string First = "first@example.org", Second = "second@example.net";
    private static CancellationToken Ct => CancellationToken.None;

    private async Task<(DeliveryLab Lab, FakeSmtpPeer Peer)> CreateAsync(bool platform, int mode)
    {
        var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema, platform ? TransportKind.PlatformRelay : null);
        var peer = new FakeSmtpPeer();
        if (platform) await lab.SavePlatformRelayAsync(peer.Port);
        else await lab.SaveTenantRelayAsync(peer.Port);
        await lab.ExecuteAsync("UPDATE email_direct_settings SET bounce_host='mx.platform.test'");
        await lab.ExecuteAsync(platform ? $"UPDATE email_platform_relay SET return_path_mode={mode}"
            : $"UPDATE email_transport_configurations SET return_path_mode={mode}");
        return (lab, peer);
    }

    private static DeliveryService Relay(DeliveryLab lab, FakeSmtpPeer peer) =>
        lab.Service(new MailKitEmailTransport(null, new SafeSocketConnector(new FakeHostResolver()), peer.Trust));

    private static string MailFrom(FakeSmtpPeer peer) =>
        peer.Commands.Single(x => x.StartsWith("MAIL ", StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task The_envelope_sender_follows_the_mode_of_the_relay(bool platform, int mode)
    {
        var (lab, peer) = await CreateAsync(platform, mode);
        await using var _ = lab;
        await using var __ = peer;
        var message = await lab.EnqueueAsync("one", First);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await Relay(lab, peer).RunOnceAsync(Ct));

        var token = await lab.ScalarAsync<Guid>($"SELECT return_path_token FROM email_outbox_deliveries WHERE message_id='{message}'");
        var expected = mode == 2 ? ReturnPathAddress.Format(token, "bounce", "mail.test") : "sender@mail.test";
        Assert.StartsWith($"MAIL FROM:<{expected}>", MailFrom(peer), StringComparison.OrdinalIgnoreCase);

        var bytes = Assert.Single(peer.Messages);
        var mime = await MimeMessage.LoadAsync(new MemoryStream(bytes), Ct);
        Assert.Equal(["Content-Transfer-Encoding", "Content-Type", "Date", "DKIM-Signature", "From", "Message-Id",
                "MIME-Version", "Subject", "To"],
            mime.Headers.Select(x => x.Field).Concat(mime.Body!.Headers.Select(x => x.Field))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var signature = mime.Headers[HeaderId.DkimSignature];
        Assert.NotNull(signature);
        Assert.Contains("d=mail.test;", signature);
        var signed = signature.Split(';').Select(x => x.Trim()).Single(x => x.StartsWith("h=", StringComparison.Ordinal))[2..]
            .Split(':').Select(x => x.Trim().ToLowerInvariant()).ToArray();
        foreach (var header in new[] { "from", "to", "subject", "date", "message-id", "mime-version", "content-type" })
            Assert.Contains(header, signed);
        // The token identifies the delivery to the platform only.
        Assert.DoesNotContain(token.ToString("N"), Encoding.ASCII.GetString(bytes), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_aligned_relay_falls_back_to_the_sender_once_the_bounce_host_is_removed()
    {
        var (lab, peer) = await CreateAsync(false, 2);
        await using var _ = lab;
        await using var __ = peer;
        await lab.ExecuteAsync("UPDATE email_direct_settings SET bounce_host=NULL");
        var message = await lab.EnqueueAsync("one", First);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await Relay(lab, peer).RunOnceAsync(Ct));

        Assert.StartsWith("MAIL FROM:<sender@mail.test>", MailFrom(peer), StringComparison.OrdinalIgnoreCase);
        Assert.False(await lab.ScalarAsync<bool>($"SELECT return_path_aligned FROM email_outbox_deliveries WHERE message_id='{message}'"));
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(2, "1:2")]
    public async Task A_report_comes_back_only_for_an_aligned_relay_and_never_suppresses_among_several(int mode, string bounce)
    {
        var (lab, peer) = await CreateAsync(false, mode);
        await using var _ = lab;
        await using var __ = peer;
        var message = await lab.EnqueueAsync("one", First, Second);
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await Relay(lab, peer).RunOnceAsync(Ct));
        var token = await lab.ScalarAsync<Guid>($"SELECT return_path_token FROM email_outbox_deliveries WHERE message_id='{message}'");
        await using var store = new PostgresReturnPathStore(await lab.RoleAsync(
            "rystem_feedback_accepts(text), rystem_feedback_record(uuid,text,text,boolean,integer)"));
        await store.ValidateAsync(Ct);
        var service = new FeedbackReportService(store, new InternetDeliveryReportReader());
        var address = ReturnPathAddress.Format(token, "bounce", "mail.test");

        await service.HandleAsync(address, new MemoryStream(SyntheticDsn.Postfix(address, SyntheticDsn.Group(First))), Ct);

        Assert.Equal(bounce, await lab.ScalarAsync<string>(
            "SELECT string_agg(recipient_index || ':' || kind, ',' ORDER BY recipient_index) FROM email_recipient_bounces") ?? "");
        // Every recipient saw the same return path: none of them can have another one suppressed.
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_recipient_suppressions"));
    }

    [Fact]
    public async Task A_report_for_the_one_recipient_of_an_aligned_relay_suppresses_an_unknown_mailbox()
    {
        var (lab, peer) = await CreateAsync(false, 2);
        await using var _ = lab;
        await using var __ = peer;
        var message = await lab.EnqueueAsync("one", First);
        await Relay(lab, peer).RunOnceAsync(Ct);
        var token = await lab.ScalarAsync<Guid>($"SELECT return_path_token FROM email_outbox_deliveries WHERE message_id='{message}'");
        await using var store = new PostgresReturnPathStore(await lab.RoleAsync(
            "rystem_feedback_accepts(text), rystem_feedback_record(uuid,text,text,boolean,integer)"));
        await store.ValidateAsync(Ct);
        var address = ReturnPathAddress.Format(token, "bounce", "mail.test");

        await new FeedbackReportService(store, new InternetDeliveryReportReader())
            .HandleAsync(address, new MemoryStream(SyntheticDsn.Postfix(address, SyntheticDsn.Group(First))), Ct);

        Assert.Equal(First, await lab.ScalarAsync<string>("SELECT address FROM email_recipient_suppressions"));
    }
}
