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
        $"SELECT COALESCE(sum(refused),0)::bigint FROM email_content_counts WHERE tenant_id='{world.Lab.Tenant}'");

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

    private static Task<long> UncheckedAsync(SubmissionWorld world) => world.Lab.Mail.ScalarAsync<long>(
        $"SELECT COALESCE(sum(unchecked),0)::bigint FROM email_content_counts WHERE tenant_id='{world.Lab.Tenant}'");

    [Fact]
    public async Task A_filter_that_cannot_be_reached_lets_mail_through_unless_told_to_refuse()
    {
        var filter = await FakeRspamd.StartAsync();
        var url = filter.Url;
        await filter.DisposeAsync();
        await using var world = await WorldAsync();
        await using var open = world.Start(("ContentFilter:Rspamd:Url", url));
        await using (var wire = await world.SignedInAsync(open))
            Assert.StartsWith("250 ", await SendAsync(wire, Marked("Hello")));
        await using var strict = world.Start(("ContentFilter:Rspamd:Url", url),
            ("ContentFilter:RefuseWhenUnavailable", "true"));
        await using (var wire = await world.SignedInAsync(strict))
            Assert.StartsWith("451 4.7.1 ", await SendAsync(wire, Marked("Hello")));

        Assert.Equal(1L, await world.QueuedAsync());
        Assert.Equal(1L, await UncheckedAsync(world));
        Assert.Equal(0L, await RefusedAsync(world));
    }

    [Theory]
    [InlineData(FakeRspamd.Behaviour.Fail)]
    [InlineData(FakeRspamd.Behaviour.Dropped)]
    public async Task A_filter_that_has_the_message_and_gives_no_verdict_gets_it_451(FakeRspamd.Behaviour fault)
    {
        await using var filter = await FakeRspamd.StartAsync();
        filter.Answer = fault;
        await using var world = await WorldAsync();
        await using var host = world.Start(("ContentFilter:Rspamd:Url", filter.Url));
        await using var wire = await world.SignedInAsync(host);

        Assert.StartsWith("451 4.7.1 ", await SendAsync(wire, Marked("Hello")));

        Assert.Equal(0L, await world.QueuedAsync());
        Assert.Equal(0L, await UncheckedAsync(world));
        Assert.Equal(0L, await RefusedAsync(world));
    }

    [Fact]
    public async Task A_message_with_too_many_links_gets_554_without_asking_the_filter()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var world = await WorldAsync();
        await using var host = world.Start(("ContentFilter:Rspamd:Url", filter.Url));
        await using var wire = await world.SignedInAsync(host);
        var links = string.Concat(Enumerable.Repeat(string.Concat(Enumerable.Repeat("a.co ", 100)) + "\r\n", 1001));

        Assert.StartsWith("554 5.7.1 ", await SendAsync(wire, Marked(links)));

        Assert.Empty(filter.Checks);
        Assert.Equal(0L, await world.QueuedAsync());
        Assert.Equal(1L, await RefusedAsync(world));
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

    [Fact]
    public async Task An_acceptance_that_fails_keeps_no_database_connection()
    {
        var filter = await FakeRspamd.StartAsync();
        var url = filter.Url;
        await filter.DisposeAsync();
        await using var world = await WorldAsync();
        // One connection only: a failure that kept it would stop the next message.
        await using var host = world.Start(("ContentFilter:Rspamd:Url", url),
            ("ConnectionStrings:PostgresMailSubmit", world.Lab.SubmitRole + ";Pooling=true;Maximum Pool Size=1;Timeout=3"));
        await world.Lab.Delivery.ExecuteAsync("""
            CREATE FUNCTION synthetic_failure() RETURNS trigger LANGUAGE plpgsql AS
                $f$ BEGIN RAISE EXCEPTION 'synthetic'; END $f$;
            CREATE TRIGGER zz_synthetic_failure BEFORE INSERT ON email_outbox
                FOR EACH ROW EXECUTE FUNCTION synthetic_failure();
            """);
        await using (var wire = await world.SignedInAsync(host))
            Assert.StartsWith("4", await SendAsync(wire, Marked("Hello")));

        await world.Lab.Delivery.ExecuteAsync("DROP TRIGGER zz_synthetic_failure ON email_outbox");

        await using (var wire = await world.SignedInAsync(host))
            Assert.StartsWith("250 ", await SendAsync(wire, Marked("Hello")));
    }

    [Theory]
    [InlineData("ContentFilter:Rspamd:Url", "rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:Url", "ftp://rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:Url", "http://user:secret@rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "0")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "16")]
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
