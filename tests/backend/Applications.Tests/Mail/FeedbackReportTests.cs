using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Reports that come back to a return-path address (002-US-04), against the real database functions.</summary>
[Collection("DKIM signing")]
public sealed class FeedbackReportTests : PostgresHostFixture
{
    private const string Recipient = "first@example.org";
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class Mailbox : IAsyncDisposable
    {
        public required DirectLab Lab { get; init; }
        public required PostgresReturnPathStore Store { get; init; }
        public required FeedbackReportService Service { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Store.DisposeAsync();
            await Lab.DisposeAsync();
        }

        /// <summary>What the events say, in order: "type" or "type:reason".</summary>
        public Task<string> EventsAsync() => Lab.Lab.ScalarAsync<string>(
            "SELECT string_agg(concat_ws(':',type,reason),' ' ORDER BY sequence) FROM email_events");

        public Task<FeedbackResult> HandleAsync(string address, byte[] message) =>
            Service.HandleAsync(address, new MemoryStream(message), Ct);

        public async Task<string> AddressAsync(Guid message) => ReturnPathAddress.Format(
            await Lab.Lab.ScalarAsync<Guid>($"SELECT return_path_token FROM email_outbox_deliveries WHERE message_id='{message}'"),
            "bounce", "mail.test");

        /// <summary>bounce kind and suppression, for one recipient.</summary>
        public Task<string> StateAsync() => Lab.Lab.ScalarAsync<string>("""
            SELECT concat_ws(' ',
                (SELECT string_agg(recipient_index || '=' || kind, ',' ORDER BY recipient_index) FROM email_recipient_bounces),
                (SELECT string_agg(address || ':' || release_allowed, ',' ORDER BY address) FROM email_recipient_suppressions))
            """);
    }

    private async Task<Mailbox> CreateAsync()
    {
        var lab = await DirectLab.CreateAsync(ScopedConnection, schema);
        var store = new PostgresReturnPathStore(await lab.Lab.RoleAsync(
            "rystem_feedback_accepts(text), rystem_feedback_record(uuid,text,text,boolean,integer)"));
        await store.ValidateAsync(Ct);
        return new() { Lab = lab, Store = store, Service = new(store, new InternetDeliveryReportReader()) };
    }

    private static async Task<Guid> SentAsync(Mailbox box, string key = "one", string recipient = Recipient)
    {
        var message = await box.Lab.Lab.EnqueueAsync(key, recipient);
        await box.Lab.Service(new ScriptedTransport()).RunOnceAsync(Ct);
        return message;
    }

    [Theory]
    [InlineData("b+0123456789abcdef0123456789abcdef@bounce.mail.test", true)]
    [InlineData("B+0123456789ABCDEF0123456789ABCDEF@BOUNCE.MAIL.TEST", true)]
    // The preflight probe of 002-FR-047 check 5, at the bounce host and at a sender domain.
    [InlineData("b+00000000000000000000000000000000@bounce.mx.platform.test", true)]
    [InlineData("b+00000000000000000000000000000000@bounce.mail.test", true)]
    [InlineData("b+0123456789abcdef0123456789abcdef@returns.mail.test", false)]
    [InlineData("b+0123456789abcdef0123456789abcdef@bounce.other.test", false)]
    [InlineData("b+0123456789abcdef0123456789abcdef@mail.test", false)]
    [InlineData("b+0123456789abcdef0123456789abcdef@bounce.mail.test.other.test", false)]
    [InlineData("b+0123456789abcdef@bounce.mail.test", false)]
    [InlineData("postmaster@bounce.mail.test", false)]
    [InlineData("abuse@bounce.mail.test", false)]
    [InlineData("sender@mail.test", false)]
    [InlineData("someone@example.org", false)]
    public async Task Only_return_path_addresses_of_hosted_names_are_accepted(string address, bool accepted)
    {
        await using var box = await CreateAsync();
        Assert.Equal(accepted, await box.Service.AcceptsRecipientAsync(address, Ct));
    }

    [Fact]
    public async Task The_configured_label_and_a_claimed_domain_are_required()
    {
        await using var box = await CreateAsync();
        const string token = "b+0123456789abcdef0123456789abcdef@";
        await box.Lab.Lab.ExecuteAsync("UPDATE email_direct_settings SET return_path_label='returns'");
        Assert.True(await box.Service.AcceptsRecipientAsync(token + "returns.mail.test", Ct));
        Assert.False(await box.Service.AcceptsRecipientAsync(token + "bounce.mail.test", Ct));
        await box.Lab.Lab.ExecuteAsync("UPDATE email_domains SET claimed=false, verified_until=NULL");
        Assert.False(await box.Service.AcceptsRecipientAsync(token + "returns.mail.test", Ct));
    }

    [Fact]
    public async Task A_permanent_report_for_an_unknown_mailbox_bounces_and_suppresses_once()
    {
        await using var box = await CreateAsync();
        var message = await SentAsync(box);
        var address = await box.AddressAsync(message);
        var report = SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient));

        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(address, report));
        Assert.Equal("1=2 first@example.org:false", await box.StateAsync());
        // The same report again changes nothing.
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(address.ToUpperInvariant(), report));
        Assert.Equal("1=2 first@example.org:false", await box.StateAsync());
        Assert.Equal(message, await box.Lab.Lab.ScalarAsync<Guid>("SELECT source_message_id FROM email_recipient_suppressions"));
        Assert.Equal("email.accepted email.delivered email.bounced:mailbox_unknown", await box.EventsAsync());
        // Trusted feedback, not a new delivery: the message keeps its record.
        Assert.Equal("sent", (await box.Lab.Lab.MessageAsync(message)).State);
    }

    [Fact]
    public async Task Other_permanent_failures_bounce_without_suppressing_and_delays_are_only_noted()
    {
        await using var box = await CreateAsync();
        var address = await box.AddressAsync(await SentAsync(box));
        Task<FeedbackResult> Report(string action, string status) =>
            box.HandleAsync(address, SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient, action, status)));

        Assert.Equal(FeedbackResult.Applied, await Report("delayed", "4.4.1"));
        Assert.Equal("1=1", await box.StateAsync());
        Assert.Equal(FeedbackResult.Applied, await Report("failed", "5.7.1"));
        Assert.Equal("1=2", await box.StateAsync());
        // A later delay does not take a bounce back.
        Assert.Equal(FeedbackResult.Applied, await Report("delayed", "4.4.1"));
        Assert.Equal("1=2", await box.StateAsync());
        // Gave up after retrying: returned, but the mailbox may exist.
        Assert.Equal(FeedbackResult.Applied, await Report("failed", "4.4.7"));
        Assert.Equal("1=2", await box.StateAsync());
        // "No such mailbox" still suppresses, also after another bounce.
        Assert.Equal(FeedbackResult.Applied, await Report("failed", "5.1.1"));
        Assert.Equal("1=2 first@example.org:false", await box.StateAsync());
        foreach (var (action, status) in new[] { ("delivered", "2.0.0"), ("relayed", "2.0.0"), ("delayed", "5.1.1") })
            Assert.Equal(FeedbackResult.Ignored, await Report(action, status));
        Assert.Equal("email.accepted email.delivered email.deferred:temporary email.bounced:rejected",
            await box.EventsAsync());
    }

    [Fact]
    public async Task Reports_of_other_large_providers_are_read()
    {
        await using var box = await CreateAsync();
        var address = await box.AddressAsync(await SentAsync(box));
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(address, SyntheticDsn.Gmail(address, """
            Final-Recipient: rfc822; <First@EXAMPLE.org>
            Action: Failed
            Status: 5.1.1 (bad destination mailbox address)
            """)));
        Assert.Equal("1=2 first@example.org:false", await box.StateAsync());
    }

    [Fact]
    public async Task A_report_reaches_only_the_recipients_of_its_token()
    {
        await using var box = await CreateAsync();
        var message = await box.Lab.Lab.EnqueueAsync("two", Recipient, "second@example.net");
        for (var i = 0; i < 2; i++) await box.Lab.Service(new ScriptedTransport()).RunOnceAsync(Ct);
        var first = ReturnPathAddress.Format(await box.Lab.Lab.ScalarAsync<Guid>($"""
            SELECT d.return_path_token FROM email_outbox_deliveries d JOIN email_outbox_recipients r
                ON r.delivery_id=d.id WHERE r.message_id='{message}' AND r.ordinal=1
            """), "bounce", "mail.test");

        // Two recipients named, neither of them alone the token's: only the token's own is applied.
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(first, SyntheticDsn.Postfix(first,
            SyntheticDsn.Group("second@example.net"), SyntheticDsn.Group("stranger@example.com"))));
        Assert.Equal("", await box.StateAsync());
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(first, SyntheticDsn.Postfix(first,
            SyntheticDsn.Group("second@example.net"), SyntheticDsn.Group(Recipient))));
        Assert.Equal("1=2 first@example.org:false", await box.StateAsync());
    }

    [Fact]
    public async Task A_forwarded_address_bounces_the_one_recipient_of_the_token_without_suppressing_it()
    {
        await using var box = await CreateAsync();
        var address = await box.AddressAsync(await SentAsync(box));
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(address,
            SyntheticDsn.Postfix(address, SyntheticDsn.Group("elsewhere@forward.test"))));
        // Somewhere behind the address written to, a mailbox is missing: that says nothing final about the address.
        Assert.Equal("1=2", await box.StateAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_token_that_went_to_a_relay_is_not_accepted_from_the_Internet(int kind)
    {
        await using var box = await CreateAsync();
        var address = await box.AddressAsync(await SentAsync(box));
        // Relay deliveries report through the attested private channel only; their token travels as ENVID.
        await box.Lab.Lab.ExecuteAsync($"UPDATE email_outbox_deliveries SET kind={kind}");
        Assert.Equal(FeedbackResult.Ignored,
            await box.HandleAsync(address, SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient))));
        Assert.Equal("", await box.StateAsync());
    }

    [Fact]
    public async Task Unknown_expired_and_foreign_reports_change_nothing()
    {
        await using var box = await CreateAsync();
        var address = await box.AddressAsync(await SentAsync(box));
        var report = SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient));
        var forged = ReturnPathAddress.Format(Guid.NewGuid(), "bounce", "mail.test");

        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(forged, report));
        Assert.Equal(FeedbackResult.Ignored,
            await box.HandleAsync("b+00000000000000000000000000000000@bounce.mail.test", report));
        // The token of this domain's message under another domain's return path.
        Assert.Equal(FeedbackResult.Ignored,
            await box.HandleAsync(address.Replace("mail.test", "mx.platform.test", StringComparison.Ordinal), report));
        Assert.Equal(FeedbackResult.Rejected, await box.HandleAsync("sender@mail.test", report));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(address, SyntheticDsn.AutoReply(address)));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(address, SyntheticDsn.Complaint(address)));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(address, SyntheticDsn.Bytes("not a message")));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(address, SyntheticDsn.Postfix(address,
            SyntheticDsn.Group("not-an-address"))));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(address, SyntheticDsn.Postfix(address,
            Enumerable.Range(0, 30).Select(i => SyntheticDsn.Group(Recipient)).ToArray())));
        Assert.Equal("", await box.StateAsync());

        await box.Lab.Lab.ExecuteAsync("UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days'");
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(address, report));
        Assert.Equal("", await box.StateAsync());
    }

    private sealed class ReportBeforeCompletion(Func<Guid, Task> report) : IDeliveryTransport
    {
        public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
        {
            var grant = (await beginHandoff(ct))!;
            await report(grant.FeedbackToken);
            return new(true, grant.Recipients.Select(x => new RecipientOutcome(x, RecipientState.Accepted, 250)).ToArray(),
                null, TlsLevel.Unverified, false);
        }
    }

    [Fact]
    public async Task A_report_that_overtakes_the_end_of_its_own_delivery_is_asked_to_come_back()
    {
        await using var box = await CreateAsync();
        await box.Lab.Lab.EnqueueAsync("early", Recipient);
        FeedbackResult? early = null;
        var address = "";
        await box.Lab.Service(new ReportBeforeCompletion(async token =>
        {
            address = ReturnPathAddress.Format(token, "bounce", "mail.test");
            early = await box.HandleAsync(address, SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient)));
        })).RunOnceAsync(Ct);

        Assert.Equal(FeedbackResult.Retry, early);
        Assert.Equal("", await box.StateAsync());
        Assert.Equal(FeedbackResult.Applied,
            await box.HandleAsync(address, SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient))));
    }

    [Fact]
    public async Task A_database_that_cannot_answer_is_temporary()
    {
        await using var box = await CreateAsync();
        var address = await box.AddressAsync(await SentAsync(box));
        await box.Lab.Lab.ExecuteAsync("ALTER TABLE email_recipient_bounces RENAME TO unavailable_bounces");
        Assert.Equal(FeedbackResult.Retry,
            await box.HandleAsync(address, SyntheticDsn.Postfix(address, SyntheticDsn.Group(Recipient))));
        await box.Lab.Lab.ExecuteAsync("ALTER TABLE unavailable_bounces RENAME TO email_recipient_bounces");
        await box.Lab.Lab.ExecuteAsync("ALTER TABLE email_domains RENAME TO unavailable_domains");
        await Assert.ThrowsAnyAsync<Exception>(() => box.Service.AcceptsRecipientAsync(address, Ct));
        await box.Lab.Lab.ExecuteAsync("ALTER TABLE unavailable_domains RENAME TO email_domains");
    }
}
