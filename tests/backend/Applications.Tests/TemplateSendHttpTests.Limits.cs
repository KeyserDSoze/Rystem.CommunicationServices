using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>What the public send request answers when the organization's sending limits or pause refuse it
/// (015-AC-04, AC-13).</summary>
public sealed partial class TemplateSendHttpTests
{
    private Task Allow(int perHour, int perDay) => Execute(
        $"UPDATE email_sending_controls SET per_hour={perHour}, per_day={perDay} WHERE tenant_id='{actor.TenantId}'");

    private JsonObject OrderRequest(Guid template) => Templated(template,
        new { name = "Ada", order = 1, link = "https://example.test", items = Array.Empty<string>() });

    private async Task<(HttpStatusCode Status, JsonNode Body, double? RetryAfter)> Refusal(JsonObject body, string idempotency)
    {
        await Execute("DELETE FROM email_api_key_ingress_budget");
        using var response = await Post(body, idempotency, secretA);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text.Length == 0 ? "{}" : text)!,
            response.Headers.RetryAfter?.Delta?.TotalSeconds);
    }

    [Fact]
    public async Task A_message_over_the_allowance_is_refused_with_the_reason_and_when_to_try_again_and_is_not_billed()
    {
        var template = await Order();
        await Subscribe("active");
        await Allow(1, 100);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "first", secretA)).Status);

        foreach (var (request, idempotency) in new[] { (Inline(), "inline"), (OrderRequest(template), "templated") })
        {
            var (status, body, retry) = await Refusal(request, idempotency);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Equal("sending_limit_reached", body["code"]?.GetValue<string>());
            Assert.Equal("hour", body["window"]?.GetValue<string>());
            Assert.InRange(body["retryAfterSeconds"]!.GetValue<int>(), 3590, 3660);
            Assert.Equal(body["retryAfterSeconds"]!.GetValue<int>(), retry);
        }
        // Where the day is used up too, the longer wait is the one to say.
        await Allow(1, 1);
        var day = await Refusal(Inline(), "day");
        Assert.Equal("day", day.Body["window"]?.GetValue<string>());
        Assert.InRange(day.RetryAfter!.Value, 86_000, 86_460);

        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal("1", await Usage());
    }

    [Fact]
    public async Task A_paused_organization_is_told_so_and_a_repeat_of_an_accepted_request_is_still_answered()
    {
        var template = await Order();
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "before", secretA)).Status);
        await Execute($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{actor.TenantId}'
            """);
        const string paused = """{"code":"sending_paused"}""";

        Assert.Equal((HttpStatusCode.Forbidden, paused), await Send(Inline(), "inline", secretA));
        Assert.Equal((HttpStatusCode.Forbidden, paused), await Send(OrderRequest(template), "templated", secretA));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "before", secretA)).Status);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task Refusals_for_the_limits_and_the_pause_are_counted_by_reason_and_nothing_else()
    {
        var reasons = new ConcurrentQueue<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meters) =>
            {
                if (instrument.Name == "rystem.email.api.sending_refusals") meters.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            reasons.Enqueue(string.Join(',', tags.ToArray().Select(x => $"{x.Key}={x.Value}"))));
        listener.Start();
        await Execute("UPDATE email_sending_settings SET per_message=1");
        var two = Inline();
        two["recipients"] = new JsonArray("ada@example.org", "bo@example.org");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(two, "two", secretA)).Status);
        await Allow(1, 100);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "first", secretA)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Refusal(Inline(), "second")).Status);
        await Execute($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{actor.TenantId}'
            """);
        Assert.Equal(HttpStatusCode.Forbidden, (await Refusal(Inline(), "third")).Status);

        foreach (var reason in new[] { "too_many_recipients", "limit", "paused" })
            Assert.Contains("reason=" + reason, reasons);
        Assert.All(reasons, x => Assert.StartsWith("reason=", x, StringComparison.Ordinal));
        Assert.All(reasons, x => Assert.DoesNotContain(",", x, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Too_many_recipients_is_a_fault_of_the_request_with_the_most_that_fit()
    {
        await Execute("UPDATE email_sending_settings SET per_message=1");
        var message = Inline();
        message["recipients"] = new JsonArray("ada@example.org", "bo@example.org");

        Assert.Equal((HttpStatusCode.UnprocessableEntity, """{"code":"too_many_recipients","maximum":1}"""),
            await Send(message, "two", secretA));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
    }
}
