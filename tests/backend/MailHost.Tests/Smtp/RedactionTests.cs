using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>Whatever happens in a session, no address, name, subject, content, token or peer text is logged or
/// measured (004-FR-034).</summary>
[Collection("DKIM signing")]
public sealed class RedactionTests : MxHostFixture
{
    private sealed class Provider(CapturedLog log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => log;
        public void Dispose() { }
    }

    [Fact]
    public async Task Sessions_that_succeed_and_fail_leave_only_counters_and_random_ids()
    {
        var tags = new ConcurrentQueue<string>();
        using var meter = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Rystem.CommunicationServices.MailHost") listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, _, values, _) =>
        {
            foreach (var tag in values) tags.Enqueue($"{instrument.Name} {tag.Key}={tag.Value}");
        });
        meter.Start();
        var log = new CapturedLog();
        await using var lab = await LabAsync();
        await lab.Lab.EnqueueAsync("one", "first@example.org");
        await lab.Service(new ScriptedTransport()).RunOnceAsync(CancellationToken.None);
        var token = await lab.Lab.ScalarAsync<Guid>("SELECT return_path_token FROM email_outbox_deliveries");
        var returnPath = ReturnPathAddress.Format(token, "bounce", "mail.test");
        await using var host = Host(Settings(await lab.Lab.RoleAsync(Functions)), log: new Provider(log));
        using var client = host.CreateClient();

        async Task SessionAsync()
        {
            await using var wire = await ConnectAsync(host);
            await wire.ReplyAsync();
            await wire.CommandAsync("EHLO secret-client.example");
            await wire.CommandAsync("XSECRETCOMMAND secret-argument");
            await wire.CommandAsync("MAIL FROM:<secret-sender@remote.test>");
            await wire.CommandAsync("RCPT TO:<secret-recipient@remote.test>");
            await wire.CommandAsync($"RCPT TO:<{returnPath}>");
            await wire.CommandAsync("DATA");
            var report = Encoding.UTF8.GetString(SyntheticDsn.Postfix(returnPath, SyntheticDsn.Group("first@example.org")));
            await wire.SendAsync("Subject: secret-subject\r\n" + report + "secret-body\r\n.\r\n");
            await wire.ReplyAsync();
            await wire.CommandAsync("QUIT");
        }

        await SessionAsync();
        // The same with a database that fails under the report.
        await lab.Lab.ExecuteAsync("ALTER TABLE email_recipient_bounces RENAME TO unavailable_bounces");
        await SessionAsync();
        await using (var broken = await ConnectAsync(host))
        {
            await broken.ReplyAsync();
            await broken.SendAsync("EHLO secret-smuggle\nMAIL FROM:<secret-sender@remote.test>\r\n");
            await broken.ReplyAsync();
        }
        await Task.Delay(200);

        var everything = string.Join('\n', log.Lines.Concat(tags));
        foreach (var secret in new[]
        {
            "secret", "first@example.org", "mail.test", "bounce.", token.ToString("N"), token.ToString(), "Città",
            "Recipient address", "rystem_test"
        })
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
        // An operator sees that reports arrive, without anything about them.
        Assert.Contains(log.Lines, x => x.EndsWith("message answered 250.", StringComparison.Ordinal));
        Assert.Contains(log.Lines, x => x.EndsWith("message answered 451.", StringComparison.Ordinal));
        Assert.Contains("rystem.smtp.sessions ended=quit", tags);
        Assert.Contains("rystem.smtp.sessions ended=bare_line_break", tags);
        Assert.Contains("rystem.smtp.messages reply=2xx", tags);
        Assert.Contains("rystem.smtp.messages reply=4xx", tags);
    }
}
