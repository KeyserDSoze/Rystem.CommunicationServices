// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>No address, credential, command argument, name or content is logged or measured (009-FR-030).</summary>
[Collection("DKIM signing")]
public sealed class ImapRedactionTests : ImapHostFixture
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
                if (instrument.Name.StartsWith("rystem.imap.", StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, _, values, _) =>
        {
            foreach (var tag in values) tags.Enqueue($"{instrument.Name} {tag.Key}={tag.Value}");
        });
        meter.Start();
        var log = new CapturedLog();
        await using var world = await WorldAsync();
        await world.DeliverAsync("secret-subject", "secret-body");
        await using var host = world.Start(new Provider(log));

        await using (var wire = await world.WireAsync(host))
        {
            await wire.RunAsync("LOGIN secret-user@mail.test secret-password");
            await wire.RunAsync($"LOGIN {ImapWorld.Address} {world.Password}");
            await wire.RunAsync("XSECRETCOMMAND secret-argument");
            await wire.RunAsync("CREATE secret-folder");
            await wire.RunAsync("CREATE secret-folder");
            await wire.RunAsync("SELECT INBOX");
            await wire.RunAsync("FETCH 1 (ENVELOPE BODY[])");
            await wire.RunAsync("SEARCH TEXT secret-search HEADER X-Secret secret-value");
            // A database that fails under a command, then storage that fails under a fetch.
            await world.Lab.ExecuteAsync("ALTER TABLE mail_search_text RENAME TO unavailable_search");
            Assert.Contains("NO [UNAVAILABLE]", await wire.RunAsync("SEARCH BODY secret-search"));
            foreach (var file in Directory.GetFiles(world.Lab.Folder, "*", SearchOption.AllDirectories)) File.Delete(file);
            Assert.Contains("NO [UNAVAILABLE]", await wire.RunAsync("FETCH 1 BODY[]"));
            await wire.RunAsync("LOGOUT");
            await wire.ClosedAsync();
        }
        await UntilAsync(() => tags.Contains("rystem.imap.sessions ended=logout"));

        var everything = string.Join('\n', log.Lines.Concat(tags));
        foreach (var secret in new[] { "secret", "anna", "@mail.test", world.Password, "Plain body", "rystem_test" })
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(log.Lines, x => x.EndsWith("ended: logout.", StringComparison.Ordinal));
        Assert.Contains("rystem.imap.authentications result=success", tags);
        Assert.Contains("rystem.imap.authentications result=failed", tags);
    }

    private static async Task UntilAsync(Func<bool> state)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!state()) await Task.Delay(50, deadline.Token);
    }
}
