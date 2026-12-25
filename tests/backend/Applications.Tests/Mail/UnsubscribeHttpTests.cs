using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The unsubscribe option of the public API and the one-click endpoint (002-FR-043, FR-044, AC-25).</summary>
public sealed partial class TemplateSendHttpTests
{
    private const string PublicBase = "https://mail.platform.test";
    private const string OneClick = "List-Unsubscribe=One-Click";

    private Task PublicAddress() => Execute($"INSERT INTO email_unsubscribe_settings(public_base_url) VALUES ('{PublicBase}')");

    private JsonObject Unsubscribing(JsonObject request, string option = """{"mode":"hosted"}""")
    {
        request["unsubscribe"] = JsonNode.Parse(option);
        return request;
    }

    private async Task<string> LinkAsync(string body) => (string)(await Scalar(
        $"SELECT unsubscribe_url FROM email_outbox WHERE id='{JsonNode.Parse(body)!["messageId"]!.GetValue<Guid>()}'"))!;

    private async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Click(string link,
        string? field = OneClick, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, new Uri(link).PathAndQuery);
        if (request.Method == HttpMethod.Post)
            request.Content = new StringContent(field ?? "", System.Text.Encoding.ASCII, "application/x-www-form-urlencoded");
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    [Theory]
    [InlineData("""{"mode":"x"}""")]
    [InlineData("""{}""")]
    [InlineData("""{"mode":"hosted","url":"https://lists.example.com/u"}""")]
    [InlineData("""{"mode":"custom"}""")]
    [InlineData("""{"mode":"custom","url":"http://lists.example.com/u"}""")]
    [InlineData("""{"mode":"custom","mailto":""}""")]
    [InlineData("""{"mode":"hosted","extra":1}""")]
    [InlineData("""{"mode":"hosted","mode":"hosted"}""")]
    [InlineData("""{"mode":1}""")]
    [InlineData(""" "hosted" """)]
    public async Task An_invalid_unsubscribe_option_is_named(string option)
    {
        var request = Inline().ToJsonString();
        var body = request[..^1] + ",\"unsubscribe\":" + option + "}";

        var (status, answer) = await Send(body, "invalid", secretA);

        Assert.Equal((HttpStatusCode.BadRequest, """{"code":"invalid_unsubscribe"}"""), (status, answer));
    }

    [Fact]
    public async Task Hosted_refuses_several_recipients_and_null_means_no_option()
    {
        await PublicAddress();
        var several = Unsubscribing(Inline());
        several["cc"] = new JsonArray("bo@example.org");
        Assert.Equal((HttpStatusCode.BadRequest, """{"code":"invalid_unsubscribe"}"""), await Send(several, "several", secretA));

        var none = Unsubscribing(Inline(), "null");
        Assert.Equal(HttpStatusCode.Accepted, (await Send(none, "none", secretA)).Status);
        Assert.Equal(1, await Scalar("SELECT fingerprint_version FROM email_outbox"));
    }

    [Fact]
    public async Task A_one_click_post_unsubscribes_and_a_get_changes_nothing()
    {
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"unsubscribe_unavailable"}"""),
            await Send(Unsubscribing(Inline()), "first", secretA));
        await PublicAddress();
        var (status, accepted) = await Send(Unsubscribing(Inline()), "first", secretA);
        Assert.Equal(HttpStatusCode.Accepted, status);
        var link = await LinkAsync(accepted);
        Assert.StartsWith(PublicBase + "/api/email/unsubscribe/", link);
        var token = link[(link.LastIndexOf('/') + 1)..];

        var page = await Click(link, method: HttpMethod.Get);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal("text/html", page.Response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<form method=\"post\">", page.Body);
        Assert.Contains("name=\"List-Unsubscribe\" value=\"One-Click\"", page.Body);
        Assert.Equal("no-store", page.Response.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", page.Response.Headers.GetValues("Referrer-Policy").Single());
        Assert.StartsWith("default-src 'none'", page.Response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.False(page.Response.Headers.Contains("Set-Cookie"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_unsubscribes"));

        Assert.Equal(HttpStatusCode.BadRequest, (await Click(link, field: "")).Status);
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_unsubscribes"));

        var done = await Click(link);
        Assert.Equal(HttpStatusCode.OK, done.Status);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_unsubscribes WHERE sender_address='news@mail.test' AND address='ada@example.org'"));
        // Unknown, malformed and already used links answer alike.
        foreach (var other in new[] { PublicBase + "/api/email/unsubscribe/" + new string('A', 43), PublicBase + "/api/email/unsubscribe/nothing", link })
        {
            var answer = await Click(other);
            Assert.Equal((HttpStatusCode.OK, done.Body), (answer.Status, answer.Body));
            Assert.Equal(page.Body, (await Click(other, method: HttpMethod.Get)).Body);
        }

        Assert.Equal((HttpStatusCode.Conflict, """{"code":"recipient_unsubscribed"}"""),
            await Send(Unsubscribing(Inline()), "second", secretA));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "third", secretA)).Status);
        var replay = await Send(Unsubscribing(Inline()), "first", secretA);
        Assert.Equal((HttpStatusCode.Accepted, true), (replay.Status, JsonNode.Parse(replay.Body)!["duplicate"]!.GetValue<bool>()));
        Assert.DoesNotContain(logs.Notable, x => x.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_one_click_post_takes_multipart_and_refuses_large_or_insecure_requests()
    {
        await PublicAddress();
        var link = await LinkAsync((await Send(Unsubscribing(Inline()), "forms", secretA)).Body);
        var path = new Uri(link).PathAndQuery;

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await Click(link, field: OneClick + "&padding=" + new string('a', 4096))).Status);
        using (var insecure = host.CreateClient(new() { BaseAddress = new Uri("http://localhost") }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await insecure.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await insecure.PostAsync(path,
                new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]))).StatusCode);
        }
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_unsubscribes"));

        using var multipart = new MultipartFormDataContent { { new StringContent("One-Click"), "List-Unsubscribe" } };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(path, multipart)).StatusCode);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_unsubscribes"));

        await Execute($"ALTER FUNCTION {schema}.rystem_api_key_unsubscribe(bytea) RENAME TO unavailable_unsubscribe");
        var failed = await Click(link);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, ""), (failed.Status, failed.Body));
        Assert.True(failed.Response.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Unsubscribing_concerns_one_sender_and_counts_against_no_send_limit()
    {
        await PublicAddress();
        var link = await LinkAsync((await Send(Unsubscribing(Inline()), "scope", secretA)).Body);
        async Task<string> Budgets() => $"{await Scalar("SELECT coalesce(sum(attempts),0) FROM email_api_key_ingress_budget")}/"
            + $"{await Scalar("SELECT coalesce(sum(attempts),0) FROM email_send_key_budget")}";
        await ResetBudgets();
        for (var i = 0; i < 40; i++) Assert.Equal(HttpStatusCode.OK, (await Click(link)).Status);
        Assert.Equal("0/0", await Budgets());

        var other = Unsubscribing(Inline());
        other["senderId"] = billing;
        other["from"] = Billing;
        Assert.Equal(HttpStatusCode.Accepted, (await Send(other, "other-sender", secretA)).Status);
        // Every key of the organization is refused for the sender that was left.
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"recipient_unsubscribed"}"""),
            await Send(Unsubscribing(Inline()), "other-key", secretB));
    }
}
