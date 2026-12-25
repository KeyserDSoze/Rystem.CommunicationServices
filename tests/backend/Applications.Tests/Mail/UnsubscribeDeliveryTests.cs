using System.Text.RegularExpressions;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Unsubscribe headers as they leave and the effect of a one-click unsubscribe (002-FR-043, FR-044, AC-25).</summary>
[Collection("DKIM signing")]
public sealed class UnsubscribeDeliveryTests : PostgresHostFixture
{
    private const string Recipient = "first@example.org", Base = "https://mail.platform.test";
    private static CancellationToken Ct => CancellationToken.None;
    private static readonly UnsubscribeRequest Hosted = UnsubscribeRequest.TryCreate("hosted", null, null)!;

    private async Task<(DeliveryLab Lab, FakeSmtpPeer Peer)> CreateAsync(bool address = true)
    {
        var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        if (address) await lab.ExecuteAsync($"INSERT INTO email_unsubscribe_settings(public_base_url) VALUES ('{Base}')");
        return (lab, new FakeSmtpPeer());
    }

    private static async Task<(MimeMessage Mime, string[] Signed)> DeliverAsync(DeliveryLab lab, FakeSmtpPeer peer)
    {
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        var mime = await MimeMessage.LoadAsync(new MemoryStream(peer.Messages.Last()), Ct);
        var signature = mime.Headers[HeaderId.DkimSignature];
        Assert.NotNull(signature);
        return (mime, signature.Split(';').Select(x => x.Trim()).Single(x => x.StartsWith("h=", StringComparison.Ordinal))[2..]
            .Split(':').Select(x => x.Trim().ToLowerInvariant()).ToArray());
    }

    private static string Token(MimeMessage mime) => Regex.Match(mime.Headers[HeaderId.ListUnsubscribe]!,
        "^<" + Regex.Escape(Base) + "/api/email/unsubscribe/([A-Za-z0-9_-]{43})>$").Groups[1].Value;

    [Theory]
    [InlineData("https://lists.example.com/u?id=1", "leave@example.com",
        "<https://lists.example.com/u?id=1>, <mailto:leave@example.com>", "List-Unsubscribe=One-Click")]
    [InlineData(null, "leave+me@example.com", "<mailto:leave+me@example.com>", null)]
    public async Task The_callers_url_and_mailto_leave_in_signed_headers(string? url, string mailto, string header, string? post)
    {
        var (lab, peer) = await CreateAsync(address: false);
        await using var _ = lab;
        await using var __ = peer;
        var accepted = await lab.SubmitAsync("one", UnsubscribeRequest.TryCreate("custom", url, mailto), Recipient);
        Assert.Equal(OutboxEnqueueStatus.Enqueued, accepted.Status);

        var (mime, signed) = await DeliverAsync(lab, peer);

        Assert.Equal((header, post), (mime.Headers[HeaderId.ListUnsubscribe], mime.Headers[HeaderId.ListUnsubscribePost]));
        Assert.Contains("list-unsubscribe", signed);
        if (post is not null) Assert.Contains("list-unsubscribe-post", signed);
    }

    [Fact]
    public async Task A_very_long_url_stays_within_the_line_limit()
    {
        var (lab, peer) = await CreateAsync(address: false);
        await using var _ = lab;
        await using var __ = peer;
        var url = "https://lists.example.com/" + new string('a', 874);
        await lab.SubmitAsync("one", UnsubscribeRequest.TryCreate("custom", url, "leave@example.com"), Recipient);

        var (mime, _) = await DeliverAsync(lab, peer);

        Assert.Equal($"<{url}>, <mailto:leave@example.com>", mime.Headers[HeaderId.ListUnsubscribe]);
        Assert.All(System.Text.Encoding.ASCII.GetString(peer.Messages.Single()).Split("\r\n"), x => Assert.True(x.Length <= 998));
    }

    [Fact]
    public async Task A_hosted_link_is_issued_for_the_message_and_only_its_hash_identifies_it()
    {
        var (lab, peer) = await CreateAsync();
        await using var _ = lab;
        await using var __ = peer;
        var accepted = await lab.SubmitAsync("one", Hosted, Recipient);
        Assert.Equal(OutboxEnqueueStatus.Enqueued, accepted.Status);

        var (mime, signed) = await DeliverAsync(lab, peer);

        var token = Token(mime);
        Assert.NotEmpty(token);
        Assert.Equal("List-Unsubscribe=One-Click", mime.Headers[HeaderId.ListUnsubscribePost]);
        Assert.Contains("list-unsubscribe", signed);
        Assert.Contains("list-unsubscribe-post", signed);
        Assert.Equal(1L, await lab.ScalarAsync<long>(
            $"SELECT count(*) FROM email_unsubscribe_tokens WHERE token_hash=sha256(convert_to('{token}','UTF8')) "
            + $"AND sender_address='sender@mail.test' AND address='{Recipient}' AND expires_at > clock_timestamp()+interval '364 days'"));
        // A replay is the same message and issues nothing.
        Assert.Equal((OutboxEnqueueStatus.Duplicate, accepted.MessageId), Tuple(await lab.SubmitAsync("one", Hosted, Recipient)));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_unsubscribe_tokens"));
    }

    [Fact]
    public async Task An_unsubscribed_recipient_refuses_later_messages_that_ask_for_unsubscribe()
    {
        var (lab, peer) = await CreateAsync();
        await using var _ = lab;
        await using var __ = peer;
        var first = await lab.SubmitAsync("one", Hosted, Recipient);
        var (mime, _) = await DeliverAsync(lab, peer);

        await lab.Unsubscribe.ConfirmAsync(Token(mime), Ct);
        await lab.Unsubscribe.ConfirmAsync(Token(mime), Ct);

        Assert.Equal(OutboxEnqueueStatus.RecipientUnsubscribed, (await lab.SubmitAsync("two", Hosted, Recipient)).Status);
        // Every role and both modes, whatever the case of the address; nothing is enqueued.
        var custom = UnsubscribeRequest.TryCreate("custom", null, "leave@example.com");
        Assert.Equal(OutboxEnqueueStatus.RecipientUnsubscribed,
            (await lab.SubmitAsync("three", custom, "other@example.org", "FIRST@example.org")).Status);
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox"));
        // Transactional mail and replays are not affected.
        Assert.Equal(OutboxEnqueueStatus.Enqueued, (await lab.SubmitAsync("four", Recipient)).Status);
        Assert.Equal((OutboxEnqueueStatus.Duplicate, first.MessageId), Tuple(await lab.SubmitAsync("one", Hosted, Recipient)));
        // A suppressed address is reported as suppressed.
        await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{Recipient}','{lab.AdminId}')");
        Assert.Equal(OutboxEnqueueStatus.RecipientSuppressed, (await lab.SubmitAsync("five", Hosted, Recipient)).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task An_unknown_token_records_nothing(string token)
    {
        var (lab, peer) = await CreateAsync();
        await using var _ = lab;
        await using var __ = peer;

        await lab.Unsubscribe.ConfirmAsync(token, Ct);

        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_unsubscribes"));
    }

    [Fact]
    public async Task An_expired_link_records_nothing()
    {
        var (lab, peer) = await CreateAsync();
        await using var _ = lab;
        await using var __ = peer;
        await lab.SubmitAsync("one", Hosted, Recipient);
        var (mime, _) = await DeliverAsync(lab, peer);
        await lab.ExecuteAsync("UPDATE email_unsubscribe_tokens SET expires_at=clock_timestamp()-interval '1 second'");

        await lab.Unsubscribe.ConfirmAsync(Token(mime), Ct);

        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_unsubscribes"));
    }

    [Fact]
    public async Task A_hosted_link_needs_the_public_address_of_the_platform()
    {
        var (lab, peer) = await CreateAsync(address: false);
        await using var _ = lab;
        await using var __ = peer;

        Assert.Equal(OutboxEnqueueStatus.UnsubscribeUnavailable, (await lab.SubmitAsync("one", Hosted, Recipient)).Status);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox"));

        await lab.ExecuteAsync($"INSERT INTO email_unsubscribe_settings(public_base_url) VALUES ('{Base}')");
        var accepted = await lab.SubmitAsync("one", Hosted, Recipient);
        await lab.ExecuteAsync("DELETE FROM email_unsubscribe_settings");
        // Accepted once, it replays even when new links can no longer be issued.
        Assert.Equal((OutboxEnqueueStatus.Duplicate, accepted.MessageId), Tuple(await lab.SubmitAsync("one", Hosted, Recipient)));
    }

    [Fact]
    public async Task Purging_the_payload_removes_the_links_and_addresses_of_the_option()
    {
        var (lab, peer) = await CreateAsync();
        await using var _ = lab;
        await using var __ = peer;
        await lab.SubmitAsync("one", UnsubscribeRequest.TryCreate("custom", "https://lists.example.com/u?who=first", "leave@example.com"), Recipient);
        await DeliverAsync(lab, peer);

        await lab.ExecuteAsync("""
            UPDATE email_outbox SET recipients=NULL, reply_to=NULL, subject=NULL, text_body=NULL, html_body=NULL,
                from_display_name=NULL, payload_purged_at=clock_timestamp()
            """);

        Assert.True(await lab.ScalarAsync<bool>(
            "SELECT unsubscribe_url IS NULL AND unsubscribe_mailto IS NULL AND unsubscribe_mode=2 FROM email_outbox"));
    }

    private static (OutboxEnqueueStatus, Guid?) Tuple(OutboxEnqueueResult result) => (result.Status, result.MessageId);
}
