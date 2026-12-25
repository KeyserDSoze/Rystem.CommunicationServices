using System.Collections.Concurrent;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.MailHost.Inbound;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>The bounce-only listener in front of the report handler of 002 (004-AC-12, AC-13, AC-14).</summary>
public sealed class FeedbackOnlyTests : IDisposable
{
    private const string Token = "b+0123456789abcdef0123456789abcdef@";
    private readonly string folder = Directory.CreateTempSubdirectory("rystem-feedback-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    private sealed class Feedback : IFeedbackReportHandler
    {
        public ConcurrentQueue<string> Asked { get; } = new();
        public ConcurrentQueue<(string Recipient, byte[] Message)> Handled { get; } = new();
        public Func<string, bool> Accepts { get; set; } = x => x.StartsWith("b+", StringComparison.OrdinalIgnoreCase);
        public Func<FeedbackResult> Result { get; set; } = () => FeedbackResult.Applied;

        public Task<bool> AcceptsRecipientAsync(string address, CancellationToken ct)
        {
            Asked.Enqueue(address);
            return Task.FromResult(Accepts(address));
        }

        public async Task<FeedbackResult> HandleAsync(string recipientAddress, Stream message, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await message.CopyToAsync(copy, ct);
            Handled.Enqueue((recipientAddress, copy.ToArray()));
            return Result();
        }
    }

    private Task<SmtpServer> StartAsync(Feedback feedback) => SmtpServer.StartAsync(
        MxApplication.Profile(SmtpServer.Name, folder), real: new FeedbackMailHandler(feedback));

    private static async Task<Wire> OfferAsync(SmtpServer server, string recipient, string expected = "250 2.1.5 ")
    {
        var wire = await server.GreetedAsync();
        Assert.StartsWith("250 2.1.0 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.StartsWith(expected, await wire.CommandAsync($"RCPT TO:<{recipient}>"));
        return wire;
    }

    private static async Task<string> DataAsync(Wire wire, string data)
    {
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
        await wire.SendAsync(data + ".\r\n");
        return await wire.ReplyAsync();
    }

    [Fact]
    public async Task One_recipient_of_at_most_ten_mebibytes_is_offered()
    {
        await using var server = await StartAsync(new());
        await using var wire = await server.ConnectAsync();
        await wire.ReplyAsync();
        Assert.Contains("250-SIZE 10485760\n", await wire.CommandAsync("EHLO client.example"));
        Assert.StartsWith("552 5.3.4 ", await wire.CommandAsync("MAIL FROM:<> SIZE=10485761"));
        await wire.CommandAsync("MAIL FROM:<> SIZE=10485760");
        Assert.StartsWith("250 ", await wire.CommandAsync($"RCPT TO:<{Token}bounce.mail.test>"));
        Assert.StartsWith("452 4.5.3 ", await wire.CommandAsync($"RCPT TO:<{Token}bounce.other.test>"));
    }

    [Fact]
    public void A_report_listener_holds_little_and_does_not_wait_long()
    {
        var profile = MxApplication.Profile(SmtpServer.Name, folder);
        // Most reports fit in memory; a client that fills the temporary space cannot keep it for long.
        Assert.Equal((128 * 1024, TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 20),
            (profile.MemoryBufferBytes, profile.DataTimeout, profile.DataDeadline, profile.SessionLifetime,
                profile.MaximumIdleCommands));
        Assert.Equal((folder, TimeSpan.FromMinutes(5)), (profile.BufferDirectory, profile.CommandTimeout));
    }

    [Theory]
    [InlineData("B+0123456789ABCDEF0123456789ABCDEF@Bounce.Mail.Test", "250 2.1.5 ")]
    [InlineData("b+0123456789abcdef0123456789abcdef@returns.second.test", "250 2.1.5 ")]
    [InlineData("postmaster@bounce.mail.test", "550 5.1.1 ")]
    [InlineData("abuse@bounce.mail.test", "550 5.1.1 ")]
    [InlineData("someone@example.org", "550 5.1.1 ")]
    public async Task The_handler_decides_about_the_address_as_received(string recipient, string reply)
    {
        var feedback = new Feedback();
        await using var server = await StartAsync(feedback);
        await using var wire = await OfferAsync(server, recipient, reply);
        Assert.Equal([recipient], feedback.Asked);
        if (reply.StartsWith("550", StringComparison.Ordinal))
        {
            Assert.StartsWith("554 5.5.1 ", await wire.CommandAsync("DATA"));
            Assert.Empty(feedback.Handled);
        }
    }

    [Fact]
    public async Task A_handler_that_cannot_answer_about_a_recipient_is_temporary()
    {
        var feedback = new Feedback { Accepts = _ => throw new TimeoutException() };
        await using var server = await StartAsync(feedback);
        await using var wire = await OfferAsync(server, Token + "bounce.mail.test", "451 4.3.0 ");
        Assert.StartsWith("554 5.5.1 ", await wire.CommandAsync("DATA"));
    }

    [Theory]
    [InlineData(FeedbackResult.Applied, "250 2.0.0 ")]
    [InlineData(FeedbackResult.Ignored, "250 2.0.0 ")]
    [InlineData(FeedbackResult.Retry, "451 4.3.0 ")]
    [InlineData(FeedbackResult.Rejected, "550 5.7.1 ")]
    [InlineData((FeedbackResult)99, "451 4.3.0 ")]
    [InlineData(null, "451 4.3.0 ")]
    public async Task The_reply_follows_what_was_durably_done(FeedbackResult? result, string reply)
    {
        var feedback = new Feedback { Result = () => result ?? throw new TimeoutException() };
        await using var server = await StartAsync(feedback);
        await using var wire = await OfferAsync(server, Token + "bounce.mail.test");
        Assert.StartsWith(reply, await DataAsync(wire, "Subject: report\r\n\r\nx\r\n"));
    }

    [Fact]
    public async Task The_report_arrives_unmodified_and_nothing_of_it_stays()
    {
        var feedback = new Feedback();
        await using var server = await StartAsync(feedback);
        await using var wire = await OfferAsync(server, Token + "bounce.mail.test");
        // Larger than the memory buffer, with a DKIM signature header, folded lines, dots and 8-bit bytes.
        var message = "DKIM-Signature: v=1; a=rsa-sha256;\r\n\tb=abc==\r\nSubject:  two  spaces \r\n\r\n..dot\r\n.. \r\n\u00e8\r\n" +
            string.Concat(Enumerable.Repeat(new string('x', 998) + "\r\n", 3000));
        Assert.StartsWith("250 ", await DataAsync(wire, message));

        var (recipient, received) = Assert.Single(feedback.Handled);
        Assert.Equal(Token + "bounce.mail.test", recipient);
        Assert.Equal(message.Replace("\n..", "\n.", StringComparison.Ordinal), Encoding.Latin1.GetString(received));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task A_report_that_cannot_be_buffered_is_temporary()
    {
        var feedback = new Feedback();
        await using var server = await SmtpServer.StartAsync(
            MxApplication.Profile(SmtpServer.Name, Path.Combine(folder, "missing")), real: new FeedbackMailHandler(feedback));
        await using var wire = await OfferAsync(server, Token + "bounce.mail.test");
        Assert.StartsWith("451 4.3.0 ",
            await DataAsync(wire, "Subject: x\r\n\r\n" + string.Concat(Enumerable.Repeat(new string('x', 998) + "\r\n", 3000))));
        // The whole message was taken: closing while the sender still writes could lose the answer.
        Assert.StartsWith("250 ", await wire.CommandAsync("NOOP"));
        Assert.Empty(feedback.Handled);
    }
}
