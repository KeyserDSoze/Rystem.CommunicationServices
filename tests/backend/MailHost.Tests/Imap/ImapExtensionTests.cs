// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using MailKit;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>ID, QUOTA (RFC 9208) and APPENDLIMIT (009-FR-011, FR-018).</summary>
[Collection("DKIM signing")]
public sealed class ImapExtensionTests : ImapHostFixture
{
    [Fact]
    public async Task ID_names_the_server_and_nothing_more_before_and_after_signing_in()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        Assert.Equal("* ID (\"name\" \"Rystem\")", (await wire.CommandAsync("a", "ID NIL"))[0]);
        await wire.CommandAsync("s", $"LOGIN {ImapWorld.Address} {world.Password}");
        Assert.Equal("* ID (\"name\" \"Rystem\")", (await wire.CommandAsync("b", "ID (\"name\" \"client\")"))[0]);
    }

    [Fact]
    public async Task Quota_is_reported_per_mailbox_and_cannot_be_set()
    {
        await using var world = await WorldAsync();
        var (mailbox, clerk) = await world.SharedAsync(rights: 1);
        await world.DeliverAsync(body: new string('x', 3000));
        await world.DeliverAsync(context: clerk);
        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET quota_bytes = 2048000, quota_messages = 50 WHERE id='{world.Mailbox}'");
        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET quota_bytes = 1024000, quota_messages = 10 WHERE id='{mailbox}'");
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);

        var quota = await client.Inbox.GetQuotaAsync();
        Assert.Equal((4u, 2000u, 1u, 50u), (quota.CurrentStorageSize!.Value, quota.StorageLimit!.Value,
            quota.CurrentMessageCount!.Value, quota.MessageLimit!.Value));

        await using var wire = await world.SignedInAsync(host);
        var root = await wire.CommandAsync("a", "GETQUOTAROOT Shared/info@mail.test/INBOX");
        Assert.Equal("* QUOTAROOT \"Shared/info@mail.test/INBOX\" \"Shared/info@mail.test\"", root[0]);
        Assert.Equal("* QUOTA \"Shared/info@mail.test\" (STORAGE 1 1000 MESSAGE 1 10)", root[1]);
        Assert.Equal("* QUOTA \"\" (STORAGE 4 2000 MESSAGE 1 50)", (await wire.CommandAsync("b", "GETQUOTA \"\""))[0]);
        Assert.Contains("NO [NONEXISTENT]", await wire.RunAsync("GETQUOTA other"));
        Assert.Contains("NO [NOPERM]", await wire.RunAsync("SETQUOTA \"\" (STORAGE 10)"));
    }

    [Fact]
    public async Task Status_counts_what_is_marked_as_deleted()
    {
        await using var world = await WorldAsync();
        await world.DeliverAsync("one", flags: Domains.Mail.Mailboxes.MessageFlags.Deleted);
        await world.DeliverAsync("two");
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        var size = await world.Lab.ScalarAsync<long>("SELECT size FROM mail_entries WHERE flags & 8 = 8");
        Assert.Equal($"* STATUS \"INBOX\" (DELETED 1 DELETED-STORAGE {size})",
            (await wire.CommandAsync("a", "STATUS INBOX (DELETED DELETED-STORAGE)"))[0]);
    }

    [Theory]
    [InlineData(2_000_000, 26_214_400, 2_000_000)]
    [InlineData(5_000_000, 1_048_576, 1_048_576)]
    public async Task The_append_limit_is_the_smaller_of_server_and_organization(int server, int organization, int limit)
    {
        await using var world = await WorldAsync();
        await world.Lab.ExecuteAsync($"UPDATE mail_settings SET max_message_bytes = {organization}");
        await using var host = world.Start(("Imap:MaximumAppendBytes", server.ToString()));
        using var client = await world.ClientAsync(host);
        Assert.Equal((uint)limit, client.AppendLimit!.Value);
        await using var wire = await world.SignedInAsync(host);
        Assert.Contains($"APPENDLIMIT={limit}", await wire.RunAsync("CAPABILITY"));
        Assert.Equal($"* STATUS \"INBOX\" (APPENDLIMIT {limit})", (await wire.CommandAsync("a", "STATUS INBOX (APPENDLIMIT)"))[0]);
        Assert.StartsWith("b NO [TOOBIG]", (await wire.CommandAsync("b", $"APPEND INBOX {{{limit + 1}}}"))[^1]);
    }
}
