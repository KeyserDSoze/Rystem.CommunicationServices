using System.Net.Sockets;
using System.Text;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>Many, large and slow clients at once: everything accepted arrives whole, and what a client can hold is
/// bounded (004 T021).</summary>
public sealed class InboundLoadTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("rystem-load-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public async Task Many_large_messages_at_once_arrive_whole_and_leave_nothing_behind()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with
        {
            MaximumMessageBytes = 2_000_000, MemoryBufferBytes = 100_000, BufferDirectory = folder
        });
        var bodies = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            var body = $"Subject: {i}\r\n\r\n" + string.Concat(Enumerable.Repeat(new string((char)('a' + i % 26), 500) + "\r\n", 600));
            await using var wire = await server.GreetedAsync();
            await wire.CommandAsync("MAIL FROM:<>");
            await wire.CommandAsync("RCPT TO:<a@mail.test>");
            await wire.CommandAsync("DATA");
            await wire.SendAsync(body + ".\r\n");
            Assert.StartsWith("250 2.0.0 ", await wire.ReplyAsync());
            return body;
        }));
        Assert.Equal(bodies.Order(), server.Handler.Messages.Select(Encoding.Latin1.GetString).Order());
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task Connections_over_the_node_limit_are_turned_away_and_the_rest_are_served()
    {
        await using var server = await SmtpServer.StartAsync(limits: new(20, 1000, 1000));
        var wires = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => server.ConnectAsync()));
        var greetings = await Task.WhenAll(wires.Select(x => x.ReplyAsync()));
        Assert.Equal(20, greetings.Count(x => x.StartsWith("220 ", StringComparison.Ordinal)));
        Assert.Equal(40, greetings.Count(x => x.StartsWith("421 4.7.0 ", StringComparison.Ordinal)));
        foreach (var wire in wires) await wire.DisposeAsync();
    }

    [Fact]
    public async Task Clients_that_trickle_their_commands_are_given_up_while_others_are_served()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { CommandTimeout = TimeSpan.FromSeconds(1) },
            limits: new(100, 100, 1000));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var slow = Enumerable.Range(0, 30).Select(async _ =>
        {
            await using var wire = await server.ConnectAsync();
            await wire.ReplyAsync();
            var reply = wire.ReplyAsync();
            // One byte at a time never completes the line in time.
            foreach (var letter in "NOOP " + new string('a', 100))
            {
                if (reply.IsCompleted) break;
                try { await wire.SendAsync(letter.ToString()); }
                catch (IOException) { break; }
                await Task.Delay(100, stop.Token);
            }
            return await reply;
        }).ToArray();
        await using var normal = await server.GreetedAsync();
        Assert.StartsWith("250 ", await normal.CommandAsync("MAIL FROM:<>"));
        Assert.All(await Task.WhenAll(slow), x => Assert.StartsWith("421 4.4.2 ", x));
    }
}
