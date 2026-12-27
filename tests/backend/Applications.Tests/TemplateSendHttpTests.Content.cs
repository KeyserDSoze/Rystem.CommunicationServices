using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using MimeKit;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>What the public send request answers when the content filter judges the message before it is accepted
/// (015-AC-22 to AC-28).</summary>
public sealed partial class TemplateSendHttpTests
{
    private const string Rejected = """{"code":"content_rejected"}""";
    private const string NotChecked = """{"code":"content_check_unavailable"}""";

    /// <summary>The public API with the content filter configured, against a stand-in.</summary>
    private async Task<FakeRspamd> Filtered(params (string Key, string? Value)[] changes)
    {
        var filter = await FakeRspamd.StartAsync();
        var values = new Dictionary<string, string?>(settings) { ["ContentFilter:Rspamd:Url"] = filter.Url };
        foreach (var (name, value) in changes) values[name] = value;
        client.Dispose();
        await host.DisposeAsync();
        host = Host(values);
        client = Client(host);
        return filter;
    }

    private JsonObject Marked(string body)
    {
        var message = Inline();
        message["textBody"] = body;
        return message;
    }

    private async Task<long> Refused() => (long)(await Scalar(
        $"SELECT COALESCE(sum(refused),0)::bigint FROM email_content_counts WHERE tenant_id='{actor.TenantId}'"))!;

    [Fact]
    public async Task A_rejected_message_is_answered_content_rejected_and_is_neither_stored_counted_nor_billed()
    {
        await using var filter = await Filtered();
        await Subscribe("active");

        var (status, body) = await Send(Marked("Hello " + FakeRspamd.Gtube), "spam", secretA);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, Rejected), (status, body));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_sending_usage"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_usage"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_send_tenant_budget"));
        Assert.Equal(1L, await Refused());
        // The key was not used up: the corrected message goes out under it.
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Marked("Hello"), "spam", secretA)).Status);
    }

    [Fact]
    public async Task A_template_is_judged_as_it_was_rendered()
    {
        await using var filter = await Filtered();
        var template = await Order();
        var request = Templated(template,
            new { name = FakeRspamd.Gtube, order = 1, link = "https://example.test", items = Array.Empty<string>() });

        Assert.Equal((HttpStatusCode.UnprocessableEntity, Rejected), await Send(request, "templated", secretA));

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(1L, await Refused());
        Assert.Contains("Order 1 for " + FakeRspamd.Gtube, FakeRspamd.Text(Assert.Single(filter.Checks).Message));
    }

    [Theory]
    [InlineData(FakeRspamd.Behaviour.Suspicious)]
    [InlineData(FakeRspamd.Behaviour.SoftReject)]
    public async Task Only_the_reject_verdict_refuses(FakeRspamd.Behaviour verdict)
    {
        await using var filter = await Filtered();
        filter.Answer = verdict;

        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "suspicious", secretA)).Status);

        Assert.Single(filter.Checks);
        Assert.Equal(0L, await Refused());
    }

    [Fact]
    public async Task A_repeat_of_an_accepted_request_is_answered_without_being_judged_again()
    {
        await using var filter = await Filtered();
        var template = await Order();
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "inline", secretA)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(OrderRequest(template), "templated", secretA)).Status);
        Assert.Equal(2, filter.Checks.Count);
        filter.Answer = FakeRspamd.Behaviour.RejectAll;

        foreach (var (request, idempotency) in new[] { (Inline(), "inline"), (OrderRequest(template), "templated") })
        {
            var (status, body) = await Send(request, idempotency, secretA);
            Assert.Equal(HttpStatusCode.Accepted, status);
            Assert.True(JsonNode.Parse(body)!["duplicate"]!.GetValue<bool>());
        }
        // Another content under a used key is a conflict, not something to judge.
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"idempotency_conflict"}"""),
            await Send(Marked("Other"), "inline", secretA));

        Assert.Equal(2, filter.Checks.Count);
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await Refused());
    }

    private Task<long> Unchecked() => Count(
        $"SELECT COALESCE(sum(unchecked),0)::bigint FROM email_content_counts WHERE tenant_id='{actor.TenantId}'");

    private async Task<long> Count(string sql) => (long)(await Scalar(sql))!;

    /// <summary>An address nothing listens on.</summary>
    private static string Nowhere()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return $"http://127.0.0.1:{port}";
    }

    private ConcurrentQueue<string> Outcomes(out MeterListener listener)
    {
        var outcomes = new ConcurrentQueue<string>();
        listener = new MeterListener
        {
            InstrumentPublished = (instrument, meters) =>
            {
                if (instrument.Name == "rystem.email.content_filter.checks") meters.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            outcomes.Enqueue(string.Join(',', tags.ToArray().Select(x => $"{x.Key}={x.Value}"))));
        listener.Start();
        return outcomes;
    }

    [Fact]
    public async Task A_filter_that_cannot_be_reached_lets_mail_through_and_counts_it_unchecked()
    {
        var outcomes = Outcomes(out var listener);
        using var meters = listener;
        await using var filter = await Filtered(("ContentFilter:Rspamd:Url", Nowhere()));
        var template = await Order();

        Assert.Equal(HttpStatusCode.Accepted, (await Send(Marked("A private sentence"), "open", secretA)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(OrderRequest(template), "templated", secretA)).Status);

        Assert.Equal(2L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(2L, await Unchecked());
        Assert.Equal(0L, await Refused());
        Assert.Contains("outcome=unavailable", outcomes);
        Assert.Contains(logs.Notable, x => x.Contains("content filter", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs.Lines, x => x.Contains("A private sentence", StringComparison.Ordinal));
        // Neither a repeat nor a message that is not accepted counts.
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Marked("A private sentence"), "open", secretA)).Status);
        await Allow(1, 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(Inline(), "over", secretA)).Status);
        Assert.Equal(2L, await Unchecked());
    }

    [Theory]
    [InlineData(FakeRspamd.Behaviour.Fail)]
    [InlineData(FakeRspamd.Behaviour.Garbage)]
    [InlineData(FakeRspamd.Behaviour.Silent)]
    [InlineData(FakeRspamd.Behaviour.Dropped)]
    public async Task A_filter_that_has_the_message_and_gives_no_verdict_refuses_it_for_now(FakeRspamd.Behaviour fault)
    {
        var outcomes = Outcomes(out var listener);
        using var meters = listener;
        await using var filter = await Filtered(("ContentFilter:Rspamd:TimeoutSeconds", "1"));
        filter.Answer = fault;

        using var response = await Post(Marked("A private sentence"), "unjudged", secretA);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(NotChecked, await response.Content.ReadAsStringAsync());
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await Unchecked());
        Assert.Equal(0L, await Refused());
        Assert.Contains("outcome=unanswered", outcomes);
        Assert.DoesNotContain(logs.Lines, x => x.Contains("A private sentence", StringComparison.Ordinal));
        // The sender retries.
        filter.Answer = FakeRspamd.Behaviour.Judge;
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Marked("A private sentence"), "unjudged", secretA)).Status);
    }

    [Fact]
    public async Task Where_asked_a_filter_that_cannot_be_reached_refuses_temporarily()
    {
        var filter = await Filtered(("ContentFilter:RefuseWhenUnavailable", "true"));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "before", secretA)).Status);
        await filter.DisposeAsync();
        await Execute("DELETE FROM email_api_key_ingress_budget");

        using var response = await Post(Inline(), "during", secretA);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(NotChecked, await response.Content.ReadAsStringAsync());
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await Unchecked());
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "before", secretA)).Status);
    }

    private Task Rename(string? name) => Execute($"""
        UPDATE email_senders SET display_name={(name is null ? "NULL" : $"'{name}'")}, profile_version=profile_version+1
        WHERE tenant_id='{actor.TenantId}' AND id='{news}'
        """);

    [Fact]
    public async Task The_name_of_the_sender_is_judged_with_the_message()
    {
        await using var filter = await Filtered();
        var template = await Order();
        await Rename(FakeRspamd.Gtube);

        foreach (var (request, idempotency) in new[] { (Inline(), "inline"), (OrderRequest(template), "templated") })
            Assert.Equal((HttpStatusCode.UnprocessableEntity, Rejected), await Send(request, idempotency, secretA));

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(2L, await Refused());
    }

    [Theory]
    [InlineData("Old name", "New name")]
    [InlineData(null, "New name")]
    [InlineData("Old name", null)]
    public async Task A_message_whose_sender_is_renamed_while_it_is_judged_is_not_queued(string? judged, string? renamed)
    {
        await using var filter = await Filtered();
        var template = await Order();
        foreach (var (request, idempotency) in new[] { (Inline(), "inline"), (OrderRequest(template), "templated") })
        {
            await Rename(judged);
            filter.Meanwhile = _ => Rename(renamed);

            Assert.Equal((HttpStatusCode.ServiceUnavailable, NotChecked), await Send(request, idempotency, secretA));

            Assert.Equal(0L, await Scalar($"SELECT count(*) FROM email_outbox WHERE idempotency_key='{idempotency}'"));
            // The retry is judged, and queued, with the name now in force.
            filter.Meanwhile = null;
            Assert.Equal(HttpStatusCode.Accepted, (await Send(request, idempotency, secretA)).Status);
            Assert.Equal(renamed, await Scalar(
                $"SELECT from_display_name FROM email_outbox WHERE idempotency_key='{idempotency}'"));
            var last = filter.Checks.Last().Message;
            using var sent = MimeMessage.Load(new MemoryStream(last));
            Assert.Equal(renamed ?? "", sent.From.Mailboxes.Single().Name ?? "");
        }
        // The refused attempts used up nothing of the allowance.
        Assert.Equal(2L, await Scalar("SELECT COALESCE(sum(recipients),0)::bigint FROM email_sending_usage"));
    }

    [Fact]
    public async Task A_paused_or_exhausted_organization_does_not_load_the_filter()
    {
        await using var filter = await Filtered();
        var template = await Order();
        var two = Inline();
        two["recipients"] = new JsonArray("ada@example.org", "bo@example.org");
        await Execute("UPDATE email_sending_settings SET per_message=1");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(two, "two", secretA)).Status);
        Assert.Empty(filter.Checks);
        await Allow(1, 100);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "first", secretA)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(Inline(), "inline", secretA)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(OrderRequest(template), "templated", secretA)).Status);
        await Execute($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{actor.TenantId}'
            """);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(Inline(), "paused", secretA)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(OrderRequest(template), "paused-template", secretA)).Status);

        Assert.Single(filter.Checks);
    }

    [Fact]
    public async Task The_filter_is_told_the_message_and_the_organization_and_nothing_more()
    {
        await using var filter = await Filtered();
        var message = Inline();
        message["bcc"] = new JsonArray("hidden@example.org");

        Assert.Equal(HttpStatusCode.Accepted, (await Send(message, "told", secretA)).Status);

        var check = Assert.Single(filter.Checks);
        Assert.Equal("/checkv2", check.Path);
        Assert.Equal(actor.TenantId.ToString("D"), check.Headers["User"]);
        foreach (var name in new[] { "Ip", "Helo", "Hostname", "From", "Rcpt", "Deliver-To", "Authorization" })
            Assert.DoesNotContain(name, check.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        var raw = Encoding.ASCII.GetString(check.Message);
        Assert.DoesNotContain("hidden@example.org", raw, StringComparison.Ordinal);
        foreach (var header in new[] { "From: ", "To: ", "Subject: ", "Date: ", "Message-Id: ", "MIME-Version: " })
            Assert.Contains(header, raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Without_a_configured_filter_nothing_is_judged()
    {
        await using var filter = await FakeRspamd.StartAsync();
        filter.Answer = FakeRspamd.Behaviour.RejectAll;

        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "off", secretA)).Status);

        Assert.Empty(filter.Checks);
    }
}
