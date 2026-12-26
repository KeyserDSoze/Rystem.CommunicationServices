using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The public send request of an organization with a Marketplace subscription (013-AC-10, AC-12).</summary>
public sealed partial class TemplateSendHttpTests
{
    private const string Inactive = """{"code":"subscription_inactive"}""";

    private Task Subscribe(string state) => Execute($"""
        INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{actor.TenantId}','{state}')
        ON CONFLICT (subscription_id) DO UPDATE SET state='{state}'
        """);

    private Task<object?> Usage() => Scalar("""
        SELECT COALESCE(string_agg(quantity::text, ',' ORDER BY accepted_at), '') FROM marketplace_usage
        """);

    [Theory]
    [InlineData("pending")]
    [InlineData("suspended")]
    [InlineData("unsubscribed")]
    public async Task A_subscription_that_is_not_active_refuses_every_send_with_a_reason(string state)
    {
        var template = await Order();
        await Subscribe(state);

        Assert.Equal((HttpStatusCode.Forbidden, Inactive), await Send(Inline(), "inline", secretA));
        Assert.Equal((HttpStatusCode.Forbidden, Inactive),
            await Send(Templated(template, new { name = "Ada", order = 1, link = "https://example.test", items = Array.Empty<string>() }),
                "templated", secretA));

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal("", await Usage());
    }

    [Fact]
    public async Task Every_recipient_of_an_accepted_message_is_counted_once()
    {
        var template = await Order();
        await Subscribe("active");
        var message = Inline();
        message["recipients"] = new JsonArray("ada@example.org", "bo@example.org");
        message["cc"] = new JsonArray("cy@example.org");
        message["bcc"] = new JsonArray("di@example.org");

        Assert.Equal(HttpStatusCode.Accepted, (await Send(message, "four", secretA)).Status);
        // A repeat of the same request accepts nothing new.
        Assert.Equal(HttpStatusCode.Accepted, (await Send(message, "four", secretA)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Templated(template,
            new { name = "Ada", order = 1, link = "https://example.test", items = Array.Empty<string>() }), "one", secretA)).Status);
        // Refused requests count nothing.
        Assert.Equal(HttpStatusCode.Conflict, (await Send(Inline(), "four", secretA)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(Inline(), "other", "wrong")).Status);

        Assert.Equal("4,1", await Usage());
        // What was accepted stays accepted when the subscription is suspended.
        await Subscribe("suspended");
        Assert.Equal(HttpStatusCode.Accepted, (await Send(message, "four", secretA)).Status);
        Assert.Equal("4,1", await Usage());
    }
}
