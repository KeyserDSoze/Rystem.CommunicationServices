using System.Text;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>The content filter on mail submitted over SMTP, judged before it is stored (015-AC-22 to AC-27).</summary>
[Collection("DKIM signing")]
public sealed class SubmissionContentTests : SubmissionHostFixture
{
    private static Task<long> RefusedAsync(SubmissionWorld world) => world.Lab.Mail.ScalarAsync<long>(
        $"SELECT COALESCE(sum(refused),0)::bigint FROM email_content_refusals WHERE tenant_id='{world.Lab.Tenant}'");

    private static byte[] Marked(string text) => SubmissionLab.Message(body: text + "\r\n");

    [Fact]
    public async Task A_rejected_message_gets_554_and_is_neither_stored_nor_counted()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var world = await WorldAsync();
        await using var host = world.Start(("ContentFilter:Rspamd:Url", filter.Url));
        await using var wire = await world.SignedInAsync(host);

        var answer = await SendAsync(wire, Marked("Hello " + FakeRspamd.Gtube));

        Assert.StartsWith("554 5.7.1 ", answer);
        Assert.DoesNotContain("GTUBE", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_RULE_NAME", answer, StringComparison.Ordinal);
        Assert.Equal(0L, await world.QueuedAsync());
        Assert.Equal(0L, await world.Lab.Mail.ScalarAsync<long>("SELECT count(*) FROM mail_content"));
        Assert.Equal(0L, await world.Lab.Mail.ScalarAsync<long>("SELECT count(*) FROM email_sending_usage"));
        Assert.Equal(1L, await RefusedAsync(world));
        var check = Assert.Single(filter.Checks);
        Assert.Equal(world.Lab.Tenant.ToString("D"), check.Headers["User"]);
        Assert.DoesNotContain("Rcpt", check.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Ip", check.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Hello " + FakeRspamd.Gtube, Encoding.ASCII.GetString(check.Message), StringComparison.Ordinal);
        // The session goes on: the next message is judged on its own.
        Assert.StartsWith("250 ", await SendAsync(wire, Marked("Hello")));
        Assert.Equal(1L, await world.QueuedAsync());
    }

    [Fact]
    public async Task A_filter_that_cannot_answer_lets_mail_through_unless_told_to_refuse()
    {
        await using var filter = await FakeRspamd.StartAsync();
        filter.Answer = FakeRspamd.Behaviour.Fail;
        await using var world = await WorldAsync();
        await using var open = world.Start(("ContentFilter:Rspamd:Url", filter.Url));
        await using (var wire = await world.SignedInAsync(open))
            Assert.StartsWith("250 ", await SendAsync(wire, Marked("Hello")));
        await using var strict = world.Start(("ContentFilter:Rspamd:Url", filter.Url),
            ("ContentFilter:RefuseWhenUnavailable", "true"));
        await using (var wire = await world.SignedInAsync(strict))
            Assert.StartsWith("451 4.7.1 ", await SendAsync(wire, Marked("Hello")));

        Assert.Equal(1L, await world.QueuedAsync());
        Assert.Equal(0L, await RefusedAsync(world));
        Assert.Equal(2, filter.Checks.Count);
    }

    [Fact]
    public async Task A_message_the_limits_refuse_is_not_judged()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var world = await WorldAsync();
        await using var host = world.Start(("ContentFilter:Rspamd:Url", filter.Url));
        await world.Lab.Delivery.ExecuteAsync($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{world.Lab.Delivery.TenantId}'
            """);
        await using var wire = await world.SignedInAsync(host);

        Assert.StartsWith("451 4.7.1 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));

        Assert.Empty(filter.Checks);
    }

    [Theory]
    [InlineData("ContentFilter:Rspamd:Url", "rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:Url", "ftp://rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:Url", "http://user:secret@rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "0")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "31")]
    [InlineData("ContentFilter:RefuseWhenUnavailable", "sometimes")]
    public async Task A_wrong_content_filter_setting_stops_the_host(string key, string value)
    {
        await using var world = await WorldAsync();
        var settings = world.Settings(("ContentFilter:Rspamd:Url", "http://127.0.0.1:1"));
        settings[key] = value;
        await using var host = MxHostFixture.Host(settings);

        Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
    }
}
