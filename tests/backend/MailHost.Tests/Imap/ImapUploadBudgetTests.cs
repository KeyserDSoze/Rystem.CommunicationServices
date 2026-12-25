using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Messages too large to hold in memory take room in the temporary folder, which all sessions share: it is
/// promised before the message is asked for.</summary>
public sealed class ImapUploadBudgetTests : ImapHostFixture
{
    private const int MiB = 1024 * 1024;
    // More than a session holds in memory, and more than half of a share of 1 MiB.
    private const int Large = 600_000;

    private static (string, string?)[] Budget(int node) =>
    [
        ("Imap:MaximumAppendBytes", MiB.ToString()), ("Imap:MaximumUploadBytesPerPrincipal", MiB.ToString()),
        ("Imap:MaximumUploadBytes", node.ToString())
    ];

    private static byte[] Message(int length)
    {
        var header = "From: bob@sender.test\r\nSubject: large\r\n\r\n";
        var body = new StringBuilder(header);
        while (body.Length < length - 100) body.Append('a', 76).Append("\r\n");
        return Encoding.ASCII.GetBytes(body.Append('b', length - body.Length - 2).Append("\r\n").ToString());
    }

    private static async Task<string> AnnounceAsync(ImapWire wire, string tag, int length) =>
        (await wire.CommandAsync(tag, $"APPEND Drafts {{{length}}}"))[^1];

    private static async Task<string> CompleteAsync(ImapWire wire, string tag, int length)
    {
        await wire.SendAsync(Message(length));
        await wire.SendAsync("\r\n");
        return (await wire.UntilAsync(tag))[^1];
    }

    // A session that was dropped is noticed a moment later.
    private static async Task<string> EventuallyAcceptedAsync(ImapWire wire, int length)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var answer = await AnnounceAsync(wire, "r", length);
            if (answer == "+ Ready" || waited.Elapsed > TimeSpan.FromSeconds(10)) return answer;
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task A_user_over_their_share_is_refused_before_the_message_is_asked_for()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(Budget(8 * MiB));
        await using var first = await world.SignedInAsync(host);
        await using var second = await world.SignedInAsync(host);
        Assert.Equal("+ Ready", await AnnounceAsync(first, "a", Large));

        Assert.StartsWith("b NO [LIMIT] ", await AnnounceAsync(second, "b", Large));
        // Small messages take no room there, and the session goes on.
        Assert.Equal("+ Ready", await AnnounceAsync(second, "c", 1000));
        Assert.StartsWith("c OK ", await CompleteAsync(second, "c", 1000));

        // Stored: the room is free before the answer is given.
        Assert.StartsWith("a OK ", await CompleteAsync(first, "a", Large));
        Assert.Equal("+ Ready", await AnnounceAsync(second, "d", Large));
        Assert.StartsWith("d OK ", await CompleteAsync(second, "d", Large));
    }

    [Fact]
    public async Task A_session_that_goes_away_gives_its_room_back()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(Budget(8 * MiB));
        await using var second = await world.SignedInAsync(host);
        await using (var first = await world.SignedInAsync(host))
        {
            Assert.Equal("+ Ready", await AnnounceAsync(first, "a", Large));
            await first.SendAsync(Message(Large)[..200_000]);
            Assert.StartsWith("b NO [LIMIT] ", await AnnounceAsync(second, "b", Large));
        }

        Assert.Equal("+ Ready", await EventuallyAcceptedAsync(second, Large));
    }

    [Fact]
    public async Task All_users_of_a_node_share_one_room()
    {
        await using var world = await WorldAsync();
        var bruno = await world.Lab.PrincipalAsync(world.Tenant, "bruno");
        await world.Lab.MailboxAsync(world.Tenant, world.Domain, "bruno@mail.test", bruno);
        var (_, password) = await world.Lab.AppPasswordAsync(world.Tenant, bruno);
        await using var host = world.Start(Budget(MiB));
        await using var anna = await world.SignedInAsync(host);
        await using var other = await world.WireAsync(host);
        Assert.StartsWith("s OK ", (await other.CommandAsync("s", $"LOGIN bruno@mail.test {password}"))[^1]);
        Assert.Equal("+ Ready", await AnnounceAsync(anna, "a", Large));

        Assert.StartsWith("b NO [LIMIT] ", await AnnounceAsync(other, "b", Large));
    }

    [Fact]
    public async Task Copying_to_another_mailbox_takes_room_like_an_upload()
    {
        await using var world = await WorldAsync();
        await world.SharedAsync(rights: 3);
        await world.DeliverAsync(raw: Message(Large));
        await using var host = world.Start(Budget(8 * MiB));
        await using var first = await world.SignedInAsync(host);
        await using var second = await world.SignedInAsync(host);
        Assert.Contains("s1 OK", string.Join('\n', await second.CommandAsync("s1", "SELECT INBOX")));
        Assert.Equal("+ Ready", await AnnounceAsync(first, "a", Large));

        Assert.StartsWith("b NO [LIMIT] ", (await second.CommandAsync("b", "COPY 1 Shared/info@mail.test/INBOX"))[^1]);
        // Within one mailbox nothing is buffered.
        Assert.StartsWith("c OK ", (await second.CommandAsync("c", "COPY 1 Drafts"))[^1]);

        Assert.StartsWith("a OK ", await CompleteAsync(first, "a", Large));
        Assert.StartsWith("d OK ", (await second.CommandAsync("d", "COPY 1 Shared/info@mail.test/INBOX"))[^1]);
    }
}
