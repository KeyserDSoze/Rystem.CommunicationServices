using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The unsubscribe link of a templated message: the same in body and headers, issued once, and only for a
/// message that is stored (002-AC-29, 011-AC-25, AC-26).</summary>
public sealed partial class TemplateSendHttpTests
{
    private Task<Guid> Newsletter() => Published("Newsletter", "News for {{name}}",
        "<p>Hello {{name}}</p><a href=\"{{@unsubscribeUrl}}\">Leave</a>", "Hello {{name}}. Leave: {{@unsubscribeUrl}}");

    private JsonObject News1(Guid template) => Templated(template, new { name = "Ada" });

    private async Task<(Guid Id, string Html, string Text, string Url)> StoredAsync(string body)
    {
        var id = JsonNode.Parse(body)!["messageId"]!.GetValue<Guid>();
        async Task<string> Column(string name) => (string)(await Scalar($"SELECT {name} FROM email_outbox WHERE id='{id}'") ?? "");
        return (id, await Column("html_body"), await Column("text_body"), await Column("unsubscribe_url"));
    }

    private Task<object?> Tokens() => Scalar("SELECT count(*) FROM email_unsubscribe_tokens");

    [Fact]
    public async Task A_hosted_link_is_the_same_in_body_and_headers_and_a_replay_issues_nothing()
    {
        await PublicAddress();
        var template = await Newsletter();

        var (status, body) = await Send(Unsubscribing(News1(template)), "news", secretA);
        Assert.Equal(HttpStatusCode.Accepted, status);
        var stored = await StoredAsync(body);
        Assert.StartsWith(PublicBase + "/api/email/unsubscribe/", stored.Url);
        Assert.Contains($"href=\"{stored.Url}\"", stored.Html);
        Assert.Contains("Leave: " + stored.Url, stored.Text);
        Assert.Equal(5, await Scalar($"SELECT fingerprint_version FROM email_outbox WHERE id='{stored.Id}'"));
        Assert.Equal(1L, await Tokens());

        var replay = await Send(Unsubscribing(News1(template)), "news", secretA);
        Assert.Equal((HttpStatusCode.Accepted, true), (replay.Status, JsonNode.Parse(replay.Body)!["duplicate"]!.GetValue<bool>()));
        Assert.Equal(1L, await Tokens());
        // Adding or removing the option under one key is another request.
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"idempotency_conflict"}"""), await Send(News1(template), "news", secretA));

        var click = await Click(stored.Url);
        Assert.Equal(HttpStatusCode.OK, click.Status);
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"recipient_unsubscribed"}"""),
            await Send(Unsubscribing(News1(template)), "again", secretA));
    }

    [Theory]
    [InlineData("""{"mode":"custom","url":"https://lists.example.com/u?id=1&x=2"}""",
        "https://lists.example.com/u?id=1&amp;x=2", "https://lists.example.com/u?id=1&x=2")]
    [InlineData("""{"mode":"custom","mailto":"leave@example.com"}""", "mailto:leave@example.com", "mailto:leave@example.com")]
    public async Task The_callers_link_is_shown(string option, string html, string text)
    {
        var (status, body) = await Send(Unsubscribing(News1(await Newsletter()), option), "custom", secretA);

        Assert.Equal(HttpStatusCode.Accepted, status);
        var stored = await StoredAsync(body);
        Assert.Contains($"href=\"{html}\"", stored.Html);
        Assert.Contains("Leave: " + text, stored.Text);
        Assert.Equal(0L, await Tokens());
    }

    [Fact]
    public async Task Without_the_option_the_link_is_missing()
    {
        Assert.Equal((HttpStatusCode.BadRequest, """{"code":"missing_template_variable","variable":"@unsubscribeUrl"}"""),
            await Send(News1(await Newsletter()), "none", secretA));

        var optional = await Published("Optional", "s", null, "Body{{#if @unsubscribeUrl}} Leave: {{@unsubscribeUrl}}{{/if}}");
        var (status, body) = await Send(Templated(optional, null), "optional", secretA);
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("Body", (await StoredAsync(body)).Text);
    }

    [Fact]
    public async Task Without_a_public_address_a_hosted_link_cannot_be_issued()
    {
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"unsubscribe_unavailable"}"""),
            await Send(Unsubscribing(News1(await Newsletter())), "news", secretA));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task Concurrent_first_requests_store_one_message_and_one_token()
    {
        await PublicAddress();
        var template = await Newsletter();
        (HttpStatusCode Status, string Body) winner = (default, "");
        interleaved.AfterRead(async () => winner = await Send(Unsubscribing(News1(template)), "race", secretA));

        var (status, body) = await Send(Unsubscribing(News1(template)), "race", secretA);

        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Accepted), (winner.Status, status));
        Assert.Equal((await StoredAsync(winner.Body)).Id, JsonNode.Parse(body)!["messageId"]!.GetValue<Guid>());
        Assert.True(JsonNode.Parse(body)!["duplicate"]!.GetValue<bool>());
        Assert.Equal(1L, await Tokens());
        Assert.Contains($"href=\"{(await StoredAsync(winner.Body)).Url}\"", (await StoredAsync(winner.Body)).Html);
    }

    [Fact]
    public async Task A_refused_message_leaves_no_token()
    {
        await PublicAddress();
        var template = await Newsletter();
        interleaved.AfterRead(() => Execute($"UPDATE email_templates SET all_keys=false WHERE id='{template}'"));

        var (status, _) = await Send(Unsubscribing(News1(template)), "news", secretA);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(0L, await Tokens());
    }
}
