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
    [InlineData(FakeRspamd.Behaviour.Fail, ContentVerdict.Unavailable)]
    [InlineData(FakeRspamd.Behaviour.Garbage, ContentVerdict.Unavailable)]
    public async Task The_action_of_rspamd_decides(FakeRspamd.Behaviour behaviour, ContentVerdict expected)
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = behaviour;
        using var filter = Filter(rspamd.Url + "/scan/");

        Assert.Equal(expected, await filter.CheckAsync(Organization, Message, Ct));

        var check = Assert.Single(rspamd.Checks);
        Assert.Equal("/scan/checkv2", check.Path);
        Assert.Equal(Organization.ToString("D"), check.Headers["User"]);
        Assert.Equal(Message, check.Message);
    }

    [Fact]
    public async Task Silence_or_no_server_are_unavailable_and_a_cancelled_check_is_cancelled()
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        rspamd.Answer = FakeRspamd.Behaviour.Silent;
        using (var filter = Filter(rspamd.Url, 0.3))
            Assert.Equal(ContentVerdict.Unavailable, await filter.CheckAsync(Organization, Message, Ct));
        using (var filter = Filter(rspamd.Url, 30))
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filter.CheckAsync(Organization, Message, cancel.Token));
        var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var closed = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var log = new Warnings();
        using var none = new RspamdContentFilter(new Uri($"http://127.0.0.1:{closed}"), TimeSpan.FromSeconds(2), log);
        for (var i = 0; i < 3; i++) Assert.Equal(ContentVerdict.Unavailable, await none.CheckAsync(Organization, Message, Ct));
        // One warning, not one for each message of an outage; nothing of the message in it.
        Assert.DoesNotContain("Hello", Assert.Single(log.Lines), StringComparison.Ordinal);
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
    [InlineData("ContentFilter:Rspamd:TimeoutSeconds", "31")]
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
    [InlineData(false, ContentDecision.Accepted)]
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

        Assert.Equal(ContentDecision.Rejected, await check.CheckAsync(Organization, submission, Ct));

        var raw = Encoding.ASCII.GetString(filter.Seen!);
        Assert.DoesNotContain("hidden@example.org", raw, StringComparison.Ordinal);
        using var message = MimeMessage.Load(new MemoryStream(filter.Seen!));
        Assert.Equal("Prüfung " + FakeRspamd.Gtube[..10], message.Subject);
        Assert.Equal(("news@mail.test", "ada@example.org", "cc@example.org", "reply@mail.test"),
            (message.From.Mailboxes.Single().Address, message.To.Mailboxes.Single().Address,
                message.Cc.Mailboxes.Single().Address, message.ReplyTo.Mailboxes.Single().Address));
        Assert.Equal(("Plain text", "<p>Rich text</p>"), (message.TextBody, message.HtmlBody));
        Assert.EndsWith("@mail.test", message.MessageId, StringComparison.Ordinal);
        Assert.Contains("MIME-Version: 1.0", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://mail.test/leave", message.Headers["List-Unsubscribe"], StringComparison.Ordinal);
    }

    /// <summary>Against a real rspamd with the configuration of the chart, when one is given in TEST_RSPAMD.</summary>
    [Fact]
    public async Task A_real_rspamd_rejects_the_standard_test_string_and_takes_ordinary_mail()
    {
        if (Environment.GetEnvironmentVariable("TEST_RSPAMD") is not { Length: > 0 } url) return;
        using var filter = Filter(url);
        var check = new OutgoingContentCheck(filter, new MimeKitContentDraft(), true);
        Task<ContentDecision> Judge(string text, string? html = null) => check.CheckAsync(Organization,
            EmailSubmission.TryCreate(Guid.NewGuid(), "news@mail.test", ["ada@example.org"], "Your order", text, html,
                Guid.NewGuid().ToString("N"))!, Ct);

        Assert.Equal(ContentDecision.Accepted, await Judge("Your order 1234 has shipped. Thank you."));
        Assert.Equal(ContentDecision.Rejected, await Judge("Hello\n" + FakeRspamd.Gtube));
        Assert.Equal(ContentDecision.Rejected, await Judge("Hello", "<p>" + FakeRspamd.Gtube + "</p>"));
        Assert.Equal(ContentVerdict.Accept, await filter.CheckAsync(Organization, Message, Ct));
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
