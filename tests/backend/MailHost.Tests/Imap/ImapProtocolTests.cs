using System.Text;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>What a hostile or broken client can do with the bytes it sends (009-FR-018, FR-019).</summary>
[Collection("DKIM signing")]
public sealed class ImapProtocolTests : ImapHostFixture
{
    [Theory]
    [InlineData("SELECT INBOX")]
    [InlineData("EXAMINE INBOX")]
    [InlineData("LIST \"\" *")]
    [InlineData("LSUB \"\" *")]
    [InlineData("STATUS INBOX (MESSAGES)")]
    [InlineData("CREATE x")]
    [InlineData("DELETE x")]
    [InlineData("RENAME x y")]
    [InlineData("SUBSCRIBE x")]
    [InlineData("FETCH 1 FLAGS")]
    [InlineData("STORE 1 +FLAGS (\\Seen)")]
    [InlineData("SEARCH ALL")]
    [InlineData("COPY 1 Sent")]
    [InlineData("EXPUNGE")]
    [InlineData("CHECK")]
    [InlineData("CLOSE")]
    [InlineData("IDLE")]
    [InlineData("NAMESPACE")]
    [InlineData("GETQUOTAROOT INBOX")]
    [InlineData("APPEND INBOX {5+}\r\nhello")]
    public async Task Nothing_is_done_before_signing_in(string command)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        var answer = await wire.CommandAsync("a", command);
        Assert.StartsWith("a BAD ", answer[^1]);
        Assert.Single(answer);
        Assert.Equal("b OK NOOP completed", Assert.Single(await wire.CommandAsync("b", "NOOP")));
    }

    [Fact]
    public async Task Ten_bad_commands_in_a_row_end_the_session()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 9; i++) Assert.StartsWith($"x{i} BAD ", (await wire.CommandAsync($"x{i}", "XYZZY"))[^1]);
            // A good command starts the count again.
            Assert.StartsWith("ok OK ", (await wire.CommandAsync("ok", "NOOP"))[^1]);
        }
        for (var i = 0; i < 9; i++) await wire.CommandAsync($"x{i}", "XYZZY");
        await wire.SendAsync("\r\n");
        Assert.StartsWith("* BAD ", await wire.ResponseAsync());
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }

    [Theory]
    [InlineData("a NOOP\nb NOOP\r\n")]
    [InlineData("a NOOP\0\r\n")]
    [InlineData("a LOGIN \"an\rna\" x\r\n")]
    public async Task Bare_line_breaks_and_NUL_are_never_commands(string input)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        await wire.SendAsync(input + "z NOOP\r\n");
        var answers = await wire.UntilAsync("z");
        Assert.Equal("z OK NOOP completed", answers[^1]);
        Assert.DoesNotContain(answers, x => x.StartsWith("b ", StringComparison.Ordinal));
        Assert.DoesNotContain(answers, x => x.Contains(" OK ", StringComparison.Ordinal) && !x.StartsWith("z ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, 9_000)]
    [InlineData(true, 70_000)]
    public async Task An_endless_line_ends_the_session(bool signedIn, int length)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = signedIn ? await world.SignedInAsync(host) : await world.WireAsync(host);
        // A line that fits is read; one that does not is not waited for.
        Assert.StartsWith("a BAD ", (await wire.CommandAsync("a", "XYZZY " + new string('x', length - 5_000)))[^1]);
        await wire.SendAsync("b XYZZY " + new string('x', length));
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
    }

    [Fact]
    public async Task Literals_before_signing_in_are_small_and_a_large_unannounced_one_closes()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        // No continuation is offered, so the client sends nothing.
        var refused = await wire.CommandAsync("a", "LOGIN {2000}");
        Assert.StartsWith("a BAD ", refused[^1]);
        Assert.Single(refused);
        Assert.StartsWith("b OK ", (await wire.CommandAsync("b", "NOOP"))[^1]);
        await wire.SendAsync("c LOGIN {1025+}\r\n");
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_non_synchronizing_literal_above_4096_closes_the_connection_after_signing_in_too()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.SendAsync("a SELECT {5+}\r\nINBOX\r\n");
        Assert.StartsWith("a OK [READ-WRITE] ", (await wire.UntilAsync("a"))[^1]);
        await wire.SendAsync("b SEARCH TEXT {4097+}\r\n");
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
    }

    [Fact]
    public async Task Literals_and_their_count_are_bounded_after_signing_in()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        Assert.StartsWith("a BAD ", (await wire.CommandAsync("a", "SEARCH TEXT {200000}"))[^1]);
        await wire.SendAsync("b SEARCH" + string.Concat(Enumerable.Repeat(" TEXT {1+}\r\nx", 100)) + "\r\n");
        Assert.StartsWith("b BAD ", (await wire.UntilAsync("b"))[^1]);
        Assert.StartsWith("c OK ", (await wire.CommandAsync("c", "NOOP"))[^1]);
    }

    [Fact]
    public async Task Arguments_can_come_as_literals()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        var more = await wire.CommandAsync("a", $"LOGIN {{{ImapWorld.Address.Length}}}");
        Assert.StartsWith("+ ", more[^1]);
        await wire.SendAsync($"{ImapWorld.Address} {{{world.Password.Length}+}}\r\n{world.Password}\r\n");
        Assert.StartsWith("a OK ", (await wire.UntilAsync("a"))[^1]);
    }

    [Fact]
    public async Task What_the_client_names_cannot_add_a_response()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.SendAsync("a CREATE {12+}\r\nx\r\n* BYE bad\r\n");
        Assert.StartsWith("a BAD ", (await wire.UntilAsync("a"))[^1]);
        await wire.SendAsync("b CREATE {8+}\r\nsay \"hi\"\r\n");
        Assert.StartsWith("b OK ", (await wire.UntilAsync("b"))[^1]);
        var list = await wire.CommandAsync("c", "LIST \"\" \"say*\"");
        // The name travels as a literal, never inside quotes it could close.
        Assert.Equal("* LIST (\\HasNoChildren) \"/\" {8}\r\nsay \"hi\"", list[0]);
        Assert.StartsWith("c OK ", list[1]);
    }

    [Fact]
    public async Task Signing_in_must_be_done_in_time()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:LoginTimeoutSeconds", "1"));
        await using var wire = await world.WireAsync(host);
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_silent_session_is_logged_out_after_the_idle_timeout(bool idling)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:IdleTimeoutSeconds", "2"));
        await using var wire = await world.SignedInAsync(host);
        if (idling) Assert.StartsWith("+", (await wire.CommandAsync("i", "IDLE"))[^1]);
        Assert.StartsWith("* BYE Autologout", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_split_command_is_read_like_a_whole_one()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        foreach (var piece in Encoding.ASCII.GetBytes("a CAPABILITY\r\n")) await wire.SendAsync([piece]);
        Assert.Equal("a OK CAPABILITY completed", (await wire.UntilAsync("a"))[^1]);
        // Several commands in one write are answered in order.
        await wire.SendAsync("b NOOP\r\nc NOOP\r\n");
        Assert.Equal("b OK NOOP completed", await wire.ResponseAsync());
        Assert.Equal("c OK NOOP completed", await wire.ResponseAsync());
    }
}
