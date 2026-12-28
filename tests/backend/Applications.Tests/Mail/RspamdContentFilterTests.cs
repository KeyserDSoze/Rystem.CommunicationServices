using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Filtering;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The content filter of outgoing mail: rspamd over HTTP, what is asked of it and what its silence means
/// (015-AC-22 to AC-27).</summary>
public sealed class RspamdContentFilterTests
{
    private static readonly Guid Organization = Guid.Parse("3f9d0c6e-0000-4000-8000-000000000001");
    private static readonly byte[] Message = "Subject: x\r\n\r\nHello\r\n"u8.ToArray();
    private static CancellationToken Ct => CancellationToken.None;

    private static RspamdContentFilter Filter(string url, double seconds = 5) => new(new Uri(url), TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData(FakeRspamd.Behaviour.RejectAll, ContentVerdict.Reject)]
    [InlineData(FakeRspamd.Behaviour.Judge, ContentVerdict.Accept)]
    [InlineData(FakeRspamd.Behaviour.Suspicious, ContentVerdict.Accept)]
    [InlineData(FakeRspamd.Behaviour.SoftReject, ContentVerdict.Accept)]
    [InlineData(FakeRspamd.Behaviour.Fail, ContentVerdict.Unanswered)]
    [InlineData(FakeRspamd.Behaviour.Garbage, ContentVerdict.Unanswered)]
    [InlineData(FakeRspamd.Behaviour.Dropped, ContentVerdict.Unanswered)]
    [InlineData(FakeRspamd.Behaviour.Silent, ContentVerdict.Unanswered)]
    public async Task The_action_of_rspamd_decides(FakeRspamd.Behaviour behaviour, ContentVerdict expected)
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = behaviour;
        using var filter = Filter(rspamd.Url + "/scan/", 1);

        Assert.Equal(expected, await filter.CheckAsync(Organization, Message, Ct));

        var check = Assert.Single(rspamd.Checks);
        Assert.Equal("/scan/checkv2", check.Path);
        Assert.Equal(Organization.ToString("D"), check.Headers["User"]);
        Assert.Equal(Message, check.Message);
    }

    /// <summary>Only a filter that cannot be reached may let mail through unjudged: once it has the message, only a
    /// verdict does (015-AC-26).</summary>
    [Theory]
    [InlineData(FakeRspamd.Behaviour.Silent)]
    [InlineData(FakeRspamd.Behaviour.Dropped)]
    [InlineData(FakeRspamd.Behaviour.Fail)]
    [InlineData(FakeRspamd.Behaviour.Garbage)]
    public async Task A_reached_filter_without_a_verdict_refuses_for_now_whatever_the_setting(FakeRspamd.Behaviour fault)
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = fault;
        using var filter = Filter(rspamd.Url, 1);
        var check = new OutgoingContentCheck(filter, new MimeKitContentDraft(), refuseWhenUnavailable: false);

        Assert.Equal(ContentDecision.Unavailable, await check.CheckAsync(Organization, Message, Ct));
        Assert.Single(rspamd.Checks);
    }

    [Theory]
    [InlineData("closed port")]
    [InlineData("unknown name")]
    [InlineData("no TLS")]
    [InlineData("silent address")]
    public async Task A_filter_that_cannot_be_reached_is_unavailable(string fault)
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var closed = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var url = fault switch
        {
            "closed port" => $"http://127.0.0.1:{closed}",
            "unknown name" => "http://rspamd.invalid:11333",
            "no TLS" => rspamd.Url.Replace("http:", "https:", StringComparison.Ordinal),
            _ => "http://192.0.2.1:11333"
        };
        var log = new Warnings();
        using var filter = new RspamdContentFilter(new Uri(url), TimeSpan.FromSeconds(2), log);

        for (var i = 0; i < 2; i++)
            Assert.Equal(ContentVerdict.Unavailable, await filter.CheckAsync(Organization, Message, Ct));

        Assert.Empty(rspamd.Checks);
        // One warning, not one for each message of an outage; nothing of the message in it.
        Assert.DoesNotContain("Hello", Assert.Single(log.Lines), StringComparison.Ordinal);
        Assert.Equal(ContentDecision.AcceptedUnchecked,
            await new OutgoingContentCheck(filter, new MimeKitContentDraft(), false).CheckAsync(Organization, Message, Ct));
        Assert.Equal(ContentDecision.Unavailable,
            await new OutgoingContentCheck(filter, new MimeKitContentDraft(), true).CheckAsync(Organization, Message, Ct));
    }

    [Fact]
    public async Task A_cancelled_check_is_cancelled()
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = FakeRspamd.Behaviour.Silent;
        using var filter = Filter(rspamd.Url, 15);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filter.CheckAsync(Organization, Message, cancel.Token));
    }

    /// <summary>The symbols of a long reply follow its action and are not needed.</summary>
    [Theory]
    [InlineData(FakeRspamd.Behaviour.LongReply)]
    [InlineData(FakeRspamd.Behaviour.Unfinished)]
    public async Task A_reply_is_read_only_up_to_its_action(FakeRspamd.Behaviour reply)
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = reply;
        using var filter = Filter(rspamd.Url);

        Assert.Equal(ContentVerdict.Reject, await filter.CheckAsync(Organization, Message, Ct));
    }

    [Theory]
    [InlineData("""{"symbols":{"A":{"options":["x","y"],"action":"no action"}},"action":"reject"}""", ContentVerdict.Reject)]
    [InlineData("""{"symbols":{"A":{"action":"reject"}},"action":"no action"}""", ContentVerdict.Accept)]
    [InlineData("""{"symbols":{"A":{"action":"reject"}}}""", ContentVerdict.Unanswered)]
    [InlineData("""{"action":5}""", ContentVerdict.Unanswered)]
    [InlineData("""["reject"]""", ContentVerdict.Unanswered)]
    [InlineData("""{"score":1,""", ContentVerdict.Unanswered)]
    public async Task Only_the_action_of_the_reply_itself_counts(string reply, ContentVerdict expected)
    {
        using var server = new OneReply(reply);
        using var filter = Filter(server.Url);

        Assert.Equal(expected, await filter.CheckAsync(Organization, Message, Ct));
    }

    /// <summary>A burst of large messages must neither exhaust the filter nor keep other organizations from it
    /// (015-AC-31).</summary>
    [Fact]
    public async Task Checks_in_progress_are_bounded_per_organization_and_in_total()
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rspamd.Meanwhile = _ => release.Task;
        using var filter = Filter(rspamd.Url, 3);
        int Arrived() => rspamd.Checks.Count;
        async Task Settled(int expected)
        {
            for (var i = 0; i < 100 && Arrived() < expected; i++) await Task.Delay(20);
            await Task.Delay(200);
        }

        var one = Enumerable.Range(0, 5).Select(_ => filter.CheckAsync(Organization, Message, Ct)).ToArray();
        await Settled(2);
        Assert.Equal(2, Arrived());
        var others = Enumerable.Range(0, 10).Select(_ => filter.CheckAsync(Guid.NewGuid(), Message, Ct)).ToArray();
        await Settled(8);
        Assert.Equal(8, Arrived());
        release.SetResult();

        // Those waiting take the places that are freed.
        Assert.All(await Task.WhenAll([.. one, .. others]), x => Assert.Equal(ContentVerdict.Accept, x));
        Assert.Equal(15, Arrived());
    }

    [Fact]
    public async Task A_check_that_gets_no_place_in_time_is_not_answered_and_not_sent()
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = FakeRspamd.Behaviour.Silent;
        using var filter = Filter(rspamd.Url, 1);

        var verdicts = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => filter.CheckAsync(Organization, Message, Ct)));

        Assert.All(verdicts, x => Assert.Equal(ContentVerdict.Unanswered, x));
        Assert.Equal(2, rspamd.Checks.Count);
    }

    private const string Head = "From: a@mail.test\r\nTo: b@example.org\r\nSubject: x\r\nMIME-Version: 1.0\r\n";

    private static byte[] Text(string type, string body) =>
        Encoding.UTF8.GetBytes(Head + $"Content-Type: {type}; charset=utf-8\r\n\r\n{body}\r\n");

    private static byte[] Parts(int leaves, string type = "text/plain", string body = "x") => Encoding.UTF8.GetBytes(
        Head + "Content-Type: multipart/mixed; boundary=b\r\n\r\n" +
        string.Concat(Enumerable.Repeat($"--b\r\nContent-Type: {type}\r\n\r\n{body}\r\n", leaves)) + "--b--\r\n");

    private static byte[] Nested(int depth, bool forwarded)
    {
        var inner = "Content-Type: text/plain\r\n\r\nx\r\n";
        for (var level = depth; level > 0; level--)
            inner = forwarded ? "Content-Type: message/rfc822\r\n\r\n" + inner
                : $"Content-Type: multipart/mixed; boundary=n{level}\r\n\r\n--n{level}\r\n{inner}--n{level}--\r\n";
        return Encoding.UTF8.GetBytes(Head + inner);
    }

    private static string Repeat(string text, int times) => new StringBuilder(text.Length * times).Insert(0, text, times).ToString();

    public static TheoryData<string, bool> Shapes => new()
    {
        { "500 parts", true }, { "501 parts", false },
        { "16 levels", true }, { "17 levels", false }, { "16 forwards", true }, { "17 forwards", false },
        { "100000 links", true }, { "100001 links", false }, { "100001 html links", false },
        { "100001 addresses", false }, { "100001 links in two parts", false }, { "100001 links in an attachment", false },
        { "100000 web links", true }, { "100000 IP links", true }, { "100001 IP links", false },
        { "100001 bare IP addresses", false }, { "100001 numbered hosts", false }, { "words that are not links", true }
    };

    private static byte[] Shaped(string shape) => shape switch
    {
        // The container counts as a part.
        "500 parts" => Parts(499),
        "501 parts" => Parts(500),
        "16 levels" => Nested(16, false),
        "17 levels" => Nested(17, false),
        "16 forwards" => Nested(16, true),
        "17 forwards" => Nested(17, true),
        "100000 links" => Text("text/plain", Repeat("a.co ", 100_000)),
        "100001 links" => Text("text/plain", Repeat("a.co ", 100_001)),
        "100001 html links" => Text("text/html", Repeat("<a href=//a.de></a>", 100_001)),
        "100001 addresses" => Text("text/plain", Repeat("ada@xn--p1ai.xn--p1ai,", 100_001)),
        "100001 links in two parts" => Parts(2, "text/plain", Repeat("http://a.co/x ", 50_001)),
        "100001 links in an attachment" => Encoding.UTF8.GetBytes(Head + "Content-Type: text/csv\r\n" +
            "Content-Disposition: attachment\r\n\r\n" + Repeat("ada@a.co\r\n", 100_001)),
        // A link written as a web address counts once.
        "100000 web links" => Text("text/plain", Repeat("http://a.co ", 100_000)),
        "100000 IP links" => Text("text/plain", Repeat("http://10.1.2.3 ", 100_000)),
        "100001 IP links" => Text("text/plain", Repeat("http://10.1.2.3 ", 100_001)),
        "100001 bare IP addresses" => Text("text/plain", Repeat("10.1.2.3/x ", 100_001)),
        "100001 numbered hosts" => Text("text/plain", Repeat("http://167837955 ", 100_001)),
        _ => Text("text/plain", Repeat("e.g. 1.5 version 2.0.1 of 1.000,50 end. Next... a@b \r\n", 100_001))
    };

    /// <summary>rspamd leaves unread what is nested too deep or comes after too many parts, and a flood of links
    /// costs it hundreds of megabytes: such a message is refused without asking (015-AC-32).</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task A_message_with_too_many_parts_levels_or_links_is_refused_without_asking(string shape, bool judged)
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Meanwhile = _ => Task.CompletedTask;
        rspamd.Answer = FakeRspamd.Behaviour.Suspicious;
        using var filter = Filter(rspamd.Url, 15);

        var verdict = await filter.CheckAsync(Organization, Shaped(shape), Ct);

        Assert.Equal(judged ? (ContentVerdict.Accept, 1) : (ContentVerdict.Reject, 0), (verdict, rspamd.Checks.Count));
    }

    /// <summary>Reading stops at the first part or level too many: building every part of 10 MiB of them took
    /// gigabytes (015-AC-32).</summary>
    [Theory]
    [InlineData("parts")]
    [InlineData("forwarded messages")]
    [InlineData("header lines")]
    public void Reading_stops_where_a_message_is_too_much(string shape)
    {
        const int size = 2 * 1024 * 1024;
        var message = shape switch
        {
            "parts" => Parts(size / 16, "text/plain", "x"),
            "header lines" => Encoding.UTF8.GetBytes(Head + Repeat("X-A: b\r\n", size / 8) + "\r\nx\r\n"),
            _ => Encoding.UTF8.GetBytes(Head + Repeat("Content-Type: message/rfc822\r\n\r\n", size / 34))
        };
        var before = GC.GetAllocatedBytesForCurrentThread();

        Assert.False(OutgoingMessageLimits.Allow(message));

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * 1024 * 1024);
    }

    private static OutgoingContentCheck? Configured(params (string Key, string Value)[] settings) =>
        ContentFilterConfiguration.Create(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(x => x.Key, x => (string?)x.Value)).Build(), null);

    [Fact]
    public void The_filter_is_off_until_its_address_is_set()
    {
        Assert.Null(Configured());
        Assert.Null(Configured(("ContentFilter:RefuseWhenUnavailable", "true")));
        Assert.NotNull(Configured(("ContentFilter:Rspamd:Url", "http://rspamd:11333")));
    }

    [Theory]
    [InlineData("ContentFilter:Rspamd:Url", "rspamd:11333")]
    [InlineData("ContentFilter:Rspamd:Url", "/checkv2")]
    [InlineData("ContentFilter:Rspamd:Url", "ftp://rspamd")]
    [InlineData("ContentFilter:Rspamd:Url", "http://user@rspamd")]
    [InlineData("ContentFilter:Rspamd:Url", "http://rspamd?a=1")]
    [InlineData("ContentFilter:Rspamd:Url", "http://rspamd#a")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "0")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "16")]
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "soon")]
    [InlineData("ContentFilter:RefuseWhenUnavailable", "yes")]
    public void A_wrong_setting_is_refused_at_startup(string key, string value)
    {
        var settings = new List<(string, string)> { ("ContentFilter:Rspamd:Url", "http://rspamd:11333") };
        settings.RemoveAll(x => x.Item1 == key);
        settings.Add((key, value));
        Assert.Throws<InvalidOperationException>(() => Configured([.. settings]));
    }

    [Theory]
    [InlineData(false, ContentDecision.AcceptedUnchecked)]
    [InlineData(true, ContentDecision.Unavailable)]
    public async Task A_setting_decides_what_no_answer_means(bool refuse, ContentDecision expected)
    {
        var check = new OutgoingContentCheck(new Answering(ContentVerdict.Unavailable), new MimeKitContentDraft(), refuse);
        Assert.Equal(expected, await check.CheckAsync(Organization, Message, Ct));
    }

    [Fact]
    public async Task The_judged_message_is_the_one_that_will_be_sent()
    {
        var filter = new Answering(ContentVerdict.Reject);
        var check = new OutgoingContentCheck(filter, new MimeKitContentDraft(), false);
        var submission = EmailSubmission.TryCreate(Guid.NewGuid(), "news@mail.test", ["ada@example.org"],
            "Prüfung " + FakeRspamd.Gtube[..10], "Plain text", "<p>Rich text</p>", "key", ["cc@example.org"],
            ["hidden@example.org"], ["reply@mail.test"],
            UnsubscribeRequest.TryCreate("custom", "https://mail.test/leave", null))!;

        var judged = await check.JudgeAsync(Organization, submission, "Ada  Lovelace, Prüfung", Ct);

        Assert.Equal((ContentDecision.Rejected, ContentCheck.Judged, "Ada  Lovelace, Prüfung"),
            (judged.Decision, judged.Submission.ContentCheck, judged.Submission.SenderName));

        var raw = Encoding.ASCII.GetString(filter.Seen!);
        Assert.DoesNotContain("hidden@example.org", raw, StringComparison.Ordinal);
        using var message = MimeMessage.Load(new MemoryStream(filter.Seen!));
        Assert.Equal("Prüfung " + FakeRspamd.Gtube[..10], message.Subject);
        Assert.Equal("Ada  Lovelace, Prüfung", message.From.Mailboxes.Single().Name);
        Assert.Equal(("news@mail.test", "ada@example.org", "cc@example.org", "reply@mail.test"),
            (message.From.Mailboxes.Single().Address, message.To.Mailboxes.Single().Address,
                message.Cc.Mailboxes.Single().Address, message.ReplyTo.Mailboxes.Single().Address));
        Assert.Equal(("Plain text", "<p>Rich text</p>"), (message.TextBody, message.HtmlBody));
        Assert.EndsWith("@mail.test", message.MessageId, StringComparison.Ordinal);
        Assert.Contains("MIME-Version: 1.0", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://mail.test/leave", message.Headers["List-Unsubscribe"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_header_goes_with_every_check_and_nowhere_else()
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = FakeRspamd.Behaviour.Fail;
        var log = new Warnings();
        var check = ContentFilterConfiguration.Create(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ContentFilter:Rspamd:Url"] = rspamd.Url,
                ["ContentFilter:Rspamd:SecretHeader:Name"] = "Authorization",
                ["ContentFilter:Rspamd:SecretHeader:Value"] = "Bearer synthetic-secret"
            }).Build(), log)!;

        await check.CheckAsync(Organization, Message, Ct);

        Assert.Equal("Bearer synthetic-secret", Assert.Single(rspamd.Checks).Headers["Authorization"]);
        Assert.DoesNotContain("synthetic-secret", Assert.Single(log.Lines), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Password", null)]
    [InlineData(null, "secret")]
    [InlineData("Pass word", "secret")]
    [InlineData("User", "secret")]
    [InlineData("Content-Length", "1")]
    [InlineData("Password", "two\r\nlines")]
    public void A_wrong_secret_header_is_refused_at_startup_without_naming_the_value(string? name, string? value)
    {
        var settings = new List<(string, string)> { ("ContentFilter:Rspamd:Url", "http://rspamd:11333") };
        if (name is not null) settings.Add(("ContentFilter:Rspamd:SecretHeader:Name", name));
        if (value is not null) settings.Add(("ContentFilter:Rspamd:SecretHeader:Value", value));

        var error = Assert.Throws<InvalidOperationException>(() => Configured([.. settings]));

        Assert.DoesNotContain("secret\r", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("two", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Fifteen_seconds_are_the_longest_wait() => Assert.NotNull(Configured(
        ("ContentFilter:Rspamd:Url", "http://rspamd:11333"), ("ContentFilter:Rspamd:TimeoutSeconds", "15")));

    /// <summary>Against a real rspamd with the configuration of the chart, when one is given in TEST_RSPAMD.</summary>
    [Fact]
    public async Task A_real_rspamd_rejects_the_standard_test_string_and_takes_ordinary_mail()
    {
        if (Environment.GetEnvironmentVariable("TEST_RSPAMD") is not { Length: > 0 } url) return;
        using var filter = Filter(url);
        var check = new OutgoingContentCheck(filter, new MimeKitContentDraft(), true);
        async Task<ContentDecision> Judge(string text, string? html = null) => (await check.JudgeAsync(Organization,
            EmailSubmission.TryCreate(Guid.NewGuid(), "news@mail.test", ["ada@example.org"], "Your order", text, html,
                Guid.NewGuid().ToString("N"))!, "Shop", Ct)).Decision;

        Assert.Equal(ContentDecision.Accepted, await Judge("Your order 1234 has shipped. Thank you."));
        Assert.Equal(ContentDecision.Rejected, await Judge("Hello\n" + FakeRspamd.Gtube));
        Assert.Equal(ContentDecision.Rejected, await Judge("Hello", "<p>" + FakeRspamd.Gtube + "</p>"));
        Assert.Equal(ContentVerdict.Accept, await filter.CheckAsync(Organization, Message, Ct));
    }

    /// <summary>Against a real rspamd that also has the list and the slow rule of tests/rspamd mounted, when
    /// TEST_RSPAMD_LISTS is set: what rspamd's own limits used to let through (015-AC-30, AC-32).</summary>
    [Theory]
    [InlineData("1300 links before the listed one")]
    [InlineData("30000 links before the listed one")]
    [InlineData("5000 long links and the listed one")]
    [InlineData("the listed one as the last of 500 parts")]
    [InlineData("the listed one 16 levels down")]
    [InlineData("a slow list")]
    public async Task A_real_rspamd_reads_every_link_and_waits_for_every_check(string shape)
    {
        if (Environment.GetEnvironmentVariable("TEST_RSPAMD") is not { Length: > 0 } url ||
            Environment.GetEnvironmentVariable("TEST_RSPAMD_LISTS") is not { Length: > 0 }) return;
        using var filter = Filter(url, 15);
        const string listed = "http://listed-domain.com/x";
        static string Links(int count, string path = "") => string.Concat(Enumerable.Range(0, count)
            .Select(i => $"<a href=\"http://site{i:x}.com/{path}\"></a>"));
        var message = shape switch
        {
            "1300 links before the listed one" => Text("text/html", Links(1300) + $"<a href=\"{listed}\">x</a>"),
            "30000 links before the listed one" => Text("text/html", Links(30_000) + $"<a href=\"{listed}\">x</a>"),
            // The reply names them all, and is larger than 1 MiB.
            "5000 long links and the listed one" => Text("text/html",
                $"<a href=\"{listed}\">x</a>" + Links(5000, new string('p', 200))),
            "the listed one as the last of 500 parts" => Encoding.UTF8.GetBytes(Head +
                "Content-Type: multipart/mixed; boundary=b\r\n\r\n" +
                string.Concat(Enumerable.Repeat("--b\r\nContent-Type: text/plain\r\n\r\nx\r\n", 498)) +
                $"--b\r\nContent-Type: text/plain\r\n\r\n{listed}\r\n--b--\r\n"),
            "the listed one 16 levels down" => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Nested(16, false))
                .Replace("\r\n\r\nx\r\n", $"\r\n\r\n{listed}\r\n", StringComparison.Ordinal)),
            _ => Encoding.UTF8.GetBytes(Head.Replace("Subject: x", "Subject: Slow list", StringComparison.Ordinal) +
                "Content-Type: text/plain\r\n\r\nHello\r\n")
        };

        Assert.Equal(ContentVerdict.Reject, await filter.CheckAsync(Organization, message, Ct));
    }

    /// <summary>Against a real rspamd: links only rspamd reads as links, here addresses relative to the one a page
    /// declares, are counted by rspamd itself, which refuses what it would read only in part (015-AC-32).</summary>
    [Theory]
    [InlineData(99_000, ContentVerdict.Accept)]
    [InlineData(101_000, ContentVerdict.Reject)]
    public async Task A_real_rspamd_judges_no_message_in_part(int links, ContentVerdict expected)
    {
        if (Environment.GetEnvironmentVariable("TEST_RSPAMD") is not { Length: > 0 } url) return;
        using var filter = Filter(url, 15);
        var message = Text("text/html", "<base href=\"http://site.com/\">" +
            string.Concat(Enumerable.Range(0, links).Select(i => $"<a href={i:x}></a>")));

        Assert.Equal(expected, await filter.CheckAsync(Organization, message, Ct));
    }

    /// <summary>Against a real rspamd: the empty parts that stand for attachments (001, ADR 0282) do not make ordinary
    /// files look like spam, and the text beside them is still judged.</summary>
    [Fact]
    public async Task A_real_rspamd_judges_a_message_with_attachments_as_its_text_deserves()
    {
        if (Environment.GetEnvironmentVariable("TEST_RSPAMD") is not { Length: > 0 } url) return;
        using var filter = Filter(url, 15);
        var check = new OutgoingContentCheck(filter, new MimeKitContentDraft(), true);
        const string office = "application/vnd.openxmlformats-officedocument.";
        (string Name, string Type)[] ordinary =
        [
            ("fattura 2026.pdf", "application/pdf"), ("foto città.jpg", "image/jpeg"), ("logo.png", "image/png"),
            ("archivio.zip", "application/zip"), ("lettera.docx", office + "wordprocessingml.document"),
            ("conti.xlsx", office + "spreadsheetml.sheet"), ("note.txt", "text/plain"), ("evento.ics", "text/calendar"),
            ("contratto.pdf.p7m", "application/pkcs7-mime"), ("dati.csv", "text/csv"), ("pagina.html", "text/html"),
            ("dati.bin", "application/octet-stream")
        ];
        async Task<ContentDecision> Judge(string text, IEnumerable<(string Name, string Type)> files)
        {
            var attachments = files.Select(x => AttachmentDescriptor.TryCreate(x.Name, x.Type, 1000, new string('a', 64))!)
                .Select(x => new SubmissionAttachment(Guid.NewGuid(), x.Digest(), x)).ToArray();
            var submission = EmailSubmission.TryCreate(Guid.NewGuid(), "news@mail.test", ["ada@example.org"], "Your order",
                text, null, Guid.NewGuid().ToString("N"))!.WithAttachments(attachments)!;
            return (await check.JudgeAsync(Organization, submission, "Shop", Ct)).Decision;
        }

        foreach (var file in ordinary)
            Assert.True(await Judge("Your documents are attached.", [file]) == ContentDecision.Accepted, file.Name);
        Assert.Equal(ContentDecision.Accepted, await Judge("Your documents are attached.", ordinary));
        Assert.Equal(ContentDecision.Accepted, await Judge("Your documents are attached.",
            Enumerable.Range(1, 20).Select(i => ($"documento {i}.pdf", "application/pdf"))));
        Assert.Equal(ContentDecision.Rejected, await Judge("Hello\n" + FakeRspamd.Gtube, ordinary));
    }

    private sealed class Answering(ContentVerdict verdict) : IContentFilter
    {
        public byte[]? Seen { get; private set; }
        public Task<ContentVerdict> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message, CancellationToken ct)
        {
            Seen = message.ToArray();
            return Task.FromResult(verdict);
        }
    }

    /// <summary>A server that gives one fixed reply.</summary>
    private sealed class OneReply : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);

        public OneReply(string body)
        {
            listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[4096];
                await stream.ReadAtLeastAsync(buffer, 1);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                client.Client.Shutdown(SocketShutdown.Send);
                while (await stream.ReadAsync(buffer) > 0) { }
            });
        }

        public string Url { get; }
        public void Dispose() => listener.Stop();
    }

    private sealed class Warnings : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Lines.Add(formatter(state, exception) + exception);
        }
    }
}
