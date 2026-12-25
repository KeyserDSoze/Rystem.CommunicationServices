using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The mailbox store of ADR 0252 over PostgreSQL with the restricted role of deploy/database.</summary>
public sealed class MailboxStoreTests : PostgresHostFixture
{
    private sealed class Scanner : IContentScanner
    {
        public ContentScanOutcome Answer = ContentScanOutcome.Clean;
        public Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(Answer);
        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed record World(MailLab Lab, PostgresMailboxStore Store, string Role, Scanner Scanner, Guid Tenant,
        Guid Domain, Guid Anna, Guid Mailbox, MailAccessContext Context) : IAsyncDisposable
    {
        public async Task<Guid> FolderAsync(string name, MailAccessContext? context = null) =>
            (await Store.ListFoldersAsync(context ?? Context, CancellationToken.None)).Single(x => x.Name == name).Id;

        public Task<AppendedMessage> AppendAsync(Guid folder, string subject = "Hello", string body = "Plain body.",
            MessageFlags flags = MessageFlags.None, MailAccessContext? context = null) =>
            Store.AppendAsync(context ?? Context, folder,
                new(MailLab.Message(subject, body), flags, [], DateTimeOffset.UtcNow), CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Store.DisposeAsync();
            await Lab.DisposeAsync();
        }
    }

    private static CancellationToken Ct => CancellationToken.None;

    private async Task<World> WorldAsync(long quotaBytes = 100_000_000, long quotaMessages = 10_000)
    {
        var lab = await MailLab.CreateAsync(ScopedConnection, schema);
        var tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        var anna = await lab.PrincipalAsync(tenant);
        var mailbox = await lab.MailboxAsync(tenant, domain, "anna@mail.test", anna, quotaBytes, quotaMessages);
        var role = await lab.RoleAsync("rystem_mail_access");
        var scanner = new Scanner();
        var store = new PostgresMailboxStore(role, lab.Content, scanner);
        await store.ValidateAsync(Ct);
        return new(lab, store, role, scanner, tenant, domain, anna, mailbox, new(tenant, anna, mailbox));
    }

    private static UidSet Uids(string text) => UidSet.Parse(text)!;

    private static async Task<MailStoreFailure> Refusal(Func<Task> action) =>
        (await Assert.ThrowsAsync<MailStoreException>(action)).Failure;

    [Fact]
    public async Task A_folder_view_loads_identifiers_and_flags_and_counts_what_is_deleted()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        await world.AppendAsync(inbox, "one");
        await world.AppendAsync(inbox, "two", flags: MessageFlags.Deleted | MessageFlags.Seen);
        var third = await world.AppendAsync(inbox, "three");

        var states = await world.Store.ListStatesAsync(world.Context, inbox, 1, CancellationToken.None);
        var snapshot = await world.Store.OpenFolderAsync(world.Context, inbox, false, CancellationToken.None);

        Assert.Equal([2L, 3L], states.Select(x => x.Uid));
        Assert.Equal((MessageFlags.Deleted | MessageFlags.Seen, third.ModSeq), (states[0].Flags, states[1].ModSeq));
        var entries = await world.Store.ListEntriesAsync(world.Context, inbox, null, 0, 10, CancellationToken.None);
        Assert.Equal((1L, entries[1].Size), (snapshot.Deleted, snapshot.DeletedBytes));
        var denied = world.Context with { PrincipalId = Guid.NewGuid() };
        await Assert.ThrowsAsync<MailStoreException>(() => world.Store.ListStatesAsync(denied, inbox, 0, CancellationToken.None));
    }

    [Fact]
    public async Task A_new_mailbox_has_its_folders_and_an_appended_message_reads_back()
    {
        await using var world = await WorldAsync();
        var folders = await world.Store.ListFoldersAsync(world.Context, Ct);
        Assert.Equal(["Archive", "Drafts", "INBOX", "Junk", "Sent", "Trash"], folders.Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal(SpecialUse.Junk, folders.Single(x => x.Name == "Junk").Special);
        var inbox = folders.Single(x => x.Special == SpecialUse.Inbox).Id;

        var source = MailLab.Message("Fattura di dicembre", "Il totale è 12,50 €.");
        var bytes = source.ToArray();
        var appended = await world.Store.AppendAsync(world.Context, inbox,
            new(source, MessageFlags.Flagged, ["Work"], DateTimeOffset.Parse("2026-12-25T10:00:00Z")), Ct);
        Assert.Equal(1, appended.Uid);
        var snapshot = await world.Store.OpenFolderAsync(world.Context, inbox, claimRecent: false, Ct);
        Assert.Equal((appended.UidValidity, 2L, appended.ModSeq, 1L, 1L),
            (snapshot.UidValidity, snapshot.UidNext, snapshot.HighestModSeq, snapshot.Messages, snapshot.Unseen));
        var entry = Assert.Single(await world.Store.ListEntriesAsync(world.Context, inbox, null, 0, 100, Ct));
        Assert.Equal((1L, (long)bytes.Length, MessageFlags.Flagged, "Fattura di dicembre"),
            (entry.Uid, entry.Size, entry.Flags, entry.Subject));
        Assert.Equal(["Work"], entry.Keywords);
        Assert.Contains("bob@sender.test", entry.Sender);
        Assert.Contains("anna@mail.test", entry.Recipients);
        var structure = await world.Store.GetStructureAsync(world.Context, inbox, 1, Ct);
        Assert.StartsWith("From: Bob Sender", Encoding.UTF8.GetString(structure.HeaderBlock));
        Assert.Contains("text/plain", structure.Structure);
        await using var content = await world.Store.OpenContentAsync(world.Context, inbox, 1, 0, Ct);
        var read = new MemoryStream();
        await content.CopyToAsync(read, Ct);
        Assert.Equal(bytes, read.ToArray());
        await using var partial = await world.Store.OpenContentAsync(world.Context, inbox, 1, 10, Ct);
        read = new MemoryStream();
        await partial.CopyToAsync(read, Ct);
        Assert.Equal(bytes[10..], read.ToArray());
        var quota = await world.Store.GetQuotaAsync(world.Context, Ct);
        Assert.Equal(((long)bytes.Length, 1L), (quota.UsedBytes, quota.Messages));
        // Nothing of the message is in clear in the object store.
        var stored = await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(world.Lab.Folder, "*", SearchOption.AllDirectories)), Ct);
        Assert.Equal(-1, stored.AsSpan().IndexOf("Fattura"u8));
    }

    [Fact]
    public async Task Concurrent_appends_get_distinct_identifiers_and_exact_counters()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        var archive = await world.FolderAsync("Archive");
        var appended = await Task.WhenAll(Enumerable.Range(0, 40)
            .Select(i => world.AppendAsync(i % 2 == 0 ? inbox : archive, "Message " + i)));
        foreach (var folder in new[] { inbox, archive })
        {
            var entries = await world.Store.ListEntriesAsync(world.Context, folder, null, 0, 100, Ct);
            Assert.Equal(Enumerable.Range(1, 20).Select(x => (long)x), entries.Select(x => x.Uid));
        }
        Assert.Equal(40, appended.Select(x => x.ModSeq).Distinct().Count());
        var quota = await world.Store.GetQuotaAsync(world.Context, Ct);
        Assert.Equal(40, quota.Messages);
        Assert.Equal(await world.Lab.ScalarAsync<long>("SELECT sum(size)::bigint FROM mail_entries"), quota.UsedBytes);
    }

    [Fact]
    public async Task Concurrent_appends_never_exceed_the_quota()
    {
        await using var world = await WorldAsync(quotaMessages: 5);
        var inbox = await world.FolderAsync("INBOX");
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            try { await world.AppendAsync(inbox, "Message " + i); return true; }
            catch (MailStoreException ex) when (ex.Failure == MailStoreFailure.OverQuota) { return false; }
        }));
        Assert.Equal(5, results.Count(x => x));
        Assert.Equal(5, (await world.Store.GetQuotaAsync(world.Context, Ct)).Messages);
        Assert.Equal(5L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
    }

    [Fact]
    public async Task A_client_that_synchronizes_while_others_write_misses_no_change()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        var writing = Task.WhenAll(Enumerable.Range(0, 4).Select(async writer =>
        {
            for (var i = 0; i < 15; i++)
            {
                var uid = Uids((await world.AppendAsync(inbox, $"Message {writer}-{i}")).Uid.ToString());
                if (i % 3 != 0) continue;
                await world.Store.SetFlagsAsync(world.Context, inbox, uid, FlagChange.Add, MessageFlags.Deleted, [], null, Ct);
                await world.Store.ExpungeAsync(world.Context, inbox, uid, Ct);
            }
        }));
        var known = new SortedSet<long>();
        long since = 0;
        async Task SynchronizeAsync()
        {
            var changes = await world.Store.ChangesSinceAsync(world.Context, inbox, since, Ct);
            Assert.True(changes.HighestModSeq >= since);
            known.UnionWith(changes.Changed.Select(x => x.Uid));
            known.ExceptWith(changes.Vanished);
            since = changes.HighestModSeq;
        }
        while (!writing.IsCompleted) await SynchronizeAsync();
        await writing;
        await SynchronizeAsync();
        Assert.Equal((await world.Store.ListEntriesAsync(world.Context, inbox, null, 0, 100, Ct)).Select(x => x.Uid), known);
    }

    [Fact]
    public async Task Flags_change_with_a_new_modseq_and_respect_unchanged_since()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        await world.AppendAsync(inbox);
        var second = await world.AppendAsync(inbox);
        var opened = await world.Store.OpenFolderAsync(world.Context, inbox, claimRecent: true, Ct);
        Assert.Equal([1L, 2L], opened.Recent);
        Assert.Empty((await world.Store.OpenFolderAsync(world.Context, inbox, claimRecent: true, Ct)).Recent);

        var seen = await world.Store.SetFlagsAsync(world.Context, inbox, Uids("1"), FlagChange.Add, MessageFlags.Seen, ["$Forwarded"], null, Ct);
        var entry = Assert.Single(seen.Updated);
        Assert.Equal((1L, MessageFlags.Seen), (entry.Uid, entry.Flags));
        Assert.True(entry.ModSeq > second.ModSeq);
        Assert.Equal(["$Forwarded"], entry.Keywords);
        // Changing nothing does not advance the MODSEQ.
        Assert.Empty((await world.Store.SetFlagsAsync(world.Context, inbox, Uids("1"), FlagChange.Add, MessageFlags.Seen, [], null, Ct)).Updated);

        var guarded = await world.Store.SetFlagsAsync(world.Context, inbox, Uids("1:*"), FlagChange.Replace, MessageFlags.Answered, [], second.ModSeq, Ct);
        Assert.Equal([1L], guarded.Modified);
        Assert.Equal(2, Assert.Single(guarded.Updated).Uid);
        Assert.Equal(1, (await world.Store.OpenFolderAsync(world.Context, inbox, false, Ct)).Unseen);
        var removed = await world.Store.SetFlagsAsync(world.Context, inbox, Uids("1"), FlagChange.Remove, MessageFlags.Seen, ["$forwarded"], null, Ct);
        Assert.Equal((MessageFlags.None, 0), (removed.Updated[0].Flags, removed.Updated[0].Keywords.Count));
        Assert.Equal(MailStoreFailure.Invalid, await Refusal(() =>
            world.Store.SetFlagsAsync(world.Context, inbox, Uids("1"), FlagChange.Add, MessageFlags.None, ["two words"], null, Ct)));
    }

    [Fact]
    public async Task Concurrent_flag_changes_are_all_applied()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        await world.AppendAsync(inbox);
        var flags = new[] { MessageFlags.Seen, MessageFlags.Answered, MessageFlags.Flagged, MessageFlags.Draft };
        await Task.WhenAll(flags.Select(flag =>
            world.Store.SetFlagsAsync(world.Context, inbox, Uids("1"), FlagChange.Add, flag, [], null, Ct)));
        var entry = Assert.Single(await world.Store.ListEntriesAsync(world.Context, inbox, null, 0, 10, Ct));
        Assert.Equal(MessageFlags.Seen | MessageFlags.Answered | MessageFlags.Flagged | MessageFlags.Draft, entry.Flags);
    }

    [Fact]
    public async Task Copy_move_and_expunge_keep_identifiers_and_report_what_vanished()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        var archive = await world.FolderAsync("Archive");
        var trash = await world.FolderAsync("Trash");
        for (var i = 0; i < 3; i++) await world.AppendAsync(inbox, "Message " + i);
        var before = (await world.Store.OpenFolderAsync(world.Context, inbox, false, Ct)).HighestModSeq;

        var copied = await world.Store.CopyAsync(world.Context, inbox, Uids("1:2"), archive, Ct);
        Assert.Equal([(1L, 1L), (2L, 2L)], copied.Uids);
        Assert.Equal((await world.Store.OpenFolderAsync(world.Context, archive, false, Ct)).UidValidity, copied.UidValidity);
        Assert.Equal(5, (await world.Store.GetQuotaAsync(world.Context, Ct)).Messages);
        Assert.Equal("Message 1", (await world.Store.ListEntriesAsync(world.Context, archive, Uids("2"), 0, 10, Ct))[0].Subject);

        var moved = await world.Store.MoveAsync(world.Context, inbox, Uids("3"), trash, Ct);
        Assert.Equal([(3L, 1L)], moved.Uids);
        await world.Store.SetFlagsAsync(world.Context, inbox, Uids("1:2"), FlagChange.Add, MessageFlags.Deleted, [], null, Ct);
        Assert.Equal([2L], await world.Store.ExpungeAsync(world.Context, inbox, Uids("2"), Ct));
        Assert.Equal([1L], await world.Store.ExpungeAsync(world.Context, inbox, null, Ct));
        Assert.Empty(await world.Store.ExpungeAsync(world.Context, inbox, null, Ct));
        var changes = await world.Store.ChangesSinceAsync(world.Context, inbox, before, Ct);
        Assert.Empty(changes.Changed);
        Assert.Equal([1L, 2L, 3L], changes.Vanished);
        Assert.True(changes.HighestModSeq > before);
        // UIDs are never reused.
        Assert.Equal(4, (await world.AppendAsync(inbox)).Uid);
        // Copies share the content; the object stays while one entry uses it.
        Assert.Equal(4L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_content WHERE refs=1"));
        await world.Store.SetFlagsAsync(world.Context, archive, Uids("1"), FlagChange.Add, MessageFlags.Deleted, [], null, Ct);
        await world.Store.ExpungeAsync(world.Context, archive, null, Ct);
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_content WHERE refs=0 AND unreferenced_at IS NOT NULL"));
        await using var content = await world.Store.OpenContentAsync(world.Context, archive, 2, 0, Ct);
        Assert.Contains("Message 1", await new StreamReader(content).ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task Folders_are_created_renamed_with_their_children_and_deleted()
    {
        await using var world = await WorldAsync();
        var clients = await world.Store.CreateFolderAsync(world.Context, "Clienti", Ct);
        var acme = await world.Store.CreateFolderAsync(world.Context, "Clienti/Acme", Ct);
        await world.AppendAsync(acme.Id);
        var validity = (await world.Store.OpenFolderAsync(world.Context, acme.Id, false, Ct)).UidValidity;
        await world.Store.RenameFolderAsync(world.Context, clients.Id, "Archive/Clienti", Ct);
        Assert.Equal(acme.Id, await world.FolderAsync("Archive/Clienti/Acme"));
        Assert.Equal(validity, (await world.Store.OpenFolderAsync(world.Context, acme.Id, false, Ct)).UidValidity);
        await world.Store.SubscribeAsync(world.Context, acme.Id, false, Ct);
        Assert.False((await world.Store.ListFoldersAsync(world.Context, Ct)).Single(x => x.Id == acme.Id).Subscribed);

        Assert.Equal(MailStoreFailure.Exists, await Refusal(() => world.Store.CreateFolderAsync(world.Context, "inbox", Ct)));
        Assert.Equal(MailStoreFailure.Invalid, await Refusal(() => world.Store.CreateFolderAsync(world.Context, "a\r\nb", Ct)));
        var inbox = await world.FolderAsync("INBOX");
        Assert.Equal(MailStoreFailure.Invalid, await Refusal(() => world.Store.RenameFolderAsync(world.Context, inbox, "Mine", Ct)));
        Assert.Equal(MailStoreFailure.Invalid, await Refusal(() => world.Store.DeleteFolderAsync(world.Context, inbox, Ct)));
        Assert.Equal(MailStoreFailure.Invalid, await Refusal(() =>
            world.Store.RenameFolderAsync(world.Context, clients.Id, "Archive/Clienti/inside", Ct)));

        await world.Store.DeleteFolderAsync(world.Context, acme.Id, Ct);
        Assert.Equal(0, (await world.Store.GetQuotaAsync(world.Context, Ct)).Messages);
        var again = await world.Store.CreateFolderAsync(world.Context, "Archive/Clienti/Acme", Ct);
        Assert.True((await world.Store.OpenFolderAsync(world.Context, again.Id, false, Ct)).UidValidity > validity);
    }

    [Fact]
    public async Task Search_matches_headers_and_body_without_case_and_wildcards_are_literal()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        await world.AppendAsync(inbox, "Quarterly report", "The numbers of October.");
        await world.AppendAsync(inbox, "Lunch", "Pranzo lunedì al Caffè Centrale.");
        await world.AppendAsync(inbox, "Discount", "Save 50% today_only.");
        async Task<long[]> Find(MailQuery query) => (await world.Store.SearchAsync(world.Context, inbox, query, Ct)).ToArray();
        Assert.Equal(new long[] { 1L }, await Find(new(Subject: "quarterly")));
        Assert.Equal(new long[] { 2L }, await Find(new(Text: "caffè centrale")));
        Assert.Equal(new long[] { 3L }, await Find(new(Text: "50%")));
        Assert.Equal(new long[] { 3L }, await Find(new(Text: "today_only")));
        Assert.Empty(await Find(new(Text: "todayXonly")));
        Assert.Equal(new long[] { 1L, 2L, 3L }, await Find(new(From: "BOB@sender")));
        Assert.Equal(new long[] { 1L, 2L, 3L }, await Find(new(To: "anna@")));
        await world.Store.SetFlagsAsync(world.Context, inbox, Uids("2"), FlagChange.Add, MessageFlags.Seen, ["Food"], null, Ct);
        Assert.Equal(new long[] { 2L }, await Find(new(WithFlags: MessageFlags.Seen)));
        Assert.Equal(new long[] { 1L, 3L }, await Find(new(WithoutFlags: MessageFlags.Seen)));
        Assert.Equal(new long[] { 2L }, await Find(new(Keyword: "food")));
        // Expunged text is gone from the search immediately.
        await world.Store.SetFlagsAsync(world.Context, inbox, Uids("2"), FlagChange.Add, MessageFlags.Deleted, [], null, Ct);
        await world.Store.ExpungeAsync(world.Context, inbox, null, Ct);
        Assert.Empty(await Find(new(Text: "Centrale")));
        Assert.Equal(2L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_search_text"));
    }

    [Fact]
    public async Task Only_granted_principals_reach_a_mailbox()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        await world.AppendAsync(inbox);
        var carla = await world.Lab.PrincipalAsync(world.Tenant, "carla");
        var shared = await world.Lab.MailboxAsync(world.Tenant, world.Domain, "info@mail.test");
        var as_carla = new MailAccessContext(world.Tenant, carla, world.Mailbox);
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() => world.Store.ListFoldersAsync(as_carla, Ct)));
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() => world.Store.ListFoldersAsync(as_carla with { MailboxId = shared }, Ct)));
        await world.Lab.GrantAsync(world.Tenant, shared, carla, 1);
        var reading = new MailAccessContext(world.Tenant, carla, shared);
        var box = await world.FolderAsync("INBOX", reading);
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() => world.AppendAsync(box, context: reading)));
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() => world.Store.CreateFolderAsync(reading, "x", Ct)));
        Assert.Equal([(shared, MailRights.Read)],
            (await world.Store.ListAsync(world.Tenant, carla, Ct)).Select(x => (x.MailboxId, x.Rights)));
        Assert.Equal([(world.Mailbox, MailRights.Read | MailRights.Write | MailRights.SendAs)],
            (await world.Store.ListAsync(world.Tenant, world.Anna, Ct)).Select(x => (x.MailboxId, x.Rights)));

        // A folder of another mailbox is not found through one's own.
        Assert.Equal(MailStoreFailure.NotFound, await Refusal(() => world.Store.ListEntriesAsync(reading, inbox, null, 0, 10, Ct)));
        // A disabled principal or mailbox has no access.
        await world.Lab.ExecuteAsync($"UPDATE mail_principals SET enabled=false WHERE id='{carla}'");
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() => world.Store.ListFoldersAsync(reading, Ct)));

        // Another organization sees nothing, whatever it claims.
        var other = await world.Lab.TenantAsync("Other");
        var mallory = await world.Lab.PrincipalAsync(other, "mallory");
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() =>
            world.Store.ListFoldersAsync(new(other, mallory, world.Mailbox), Ct)));
        Assert.Equal(MailStoreFailure.Denied, await Refusal(() =>
            world.Store.ListFoldersAsync(new(other, world.Anna, world.Mailbox), Ct)));
    }

    [Fact]
    public async Task Row_security_hides_content_without_the_organization_and_mailbox_scope()
    {
        await using var world = await WorldAsync();
        await world.AppendAsync(await world.FolderAsync("INBOX"));
        await using var db = new NpgsqlConnection(world.Role);
        await db.OpenAsync(Ct);
        async Task<long> Count(string? tenant, string? mailboxes)
        {
            await using var transaction = await db.BeginTransactionAsync(Ct);
            await using var set = new NpgsqlCommand(
                "SELECT set_config('rystem.tenant_id',@t,true), set_config('rystem.mailbox_ids',@m,true)", db, transaction);
            set.Parameters.AddWithValue("t", tenant ?? "");
            set.Parameters.AddWithValue("m", mailboxes ?? "");
            await set.ExecuteNonQueryAsync(Ct);
            await using var count = new NpgsqlCommand(
                "SELECT (SELECT count(*) FROM mail_entries)+(SELECT count(*) FROM mail_folders)+(SELECT count(*) FROM mail_search_text)", db, transaction);
            return (long)(await count.ExecuteScalarAsync(Ct))!;
        }
        Assert.Equal(0, await Count(null, null));
        Assert.Equal(0, await Count(world.Tenant.ToString(), null));
        Assert.Equal(0, await Count(world.Tenant.ToString(), Guid.NewGuid().ToString()));
        Assert.Equal(0, await Count(Guid.NewGuid().ToString(), world.Mailbox.ToString()));
        Assert.Equal(8, await Count(world.Tenant.ToString(), world.Mailbox.ToString()));
        // Of the addresses only what names a mailbox is readable, and only within an organization.
        await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = new NpgsqlCommand("SELECT alias_id FROM mail_addresses", db);
            await command.ExecuteScalarAsync(Ct);
        });
        await using var addresses = new NpgsqlCommand("SELECT count(address) FROM mail_addresses", db);
        Assert.Equal(0L, await addresses.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task Appending_follows_the_organization_scan_policy()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        world.Scanner.Answer = ContentScanOutcome.Unavailable;
        Assert.Equal(MailStoreFailure.ScanUnavailable, await Refusal(() => world.AppendAsync(inbox)));
        world.Scanner.Answer = ContentScanOutcome.Infected;
        Assert.Equal(MailStoreFailure.Infected, await Refusal(() => world.AppendAsync(inbox)));
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_content"));
        Assert.Empty(Directory.GetFiles(world.Lab.Folder, "*", SearchOption.AllDirectories));
        await world.Lab.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,malware_scan) VALUES ('{world.Tenant}',0)");
        Assert.Equal(1, (await world.AppendAsync(inbox)).Uid);
        await world.Lab.ExecuteAsync("UPDATE mail_settings SET max_message_bytes=1048576");
        Assert.Equal(MailStoreFailure.TooLarge, await Refusal(() => world.AppendAsync(inbox, body: new string('x', 1_100_000))));
    }

    [Fact]
    public async Task What_a_mail_server_shows_comes_with_addresses_recent_counts_and_batches_of_headers()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        await world.AppendAsync(inbox, "First", "alpha in the body");
        await world.AppendAsync(inbox, "alpha in the subject", "second");
        var shared = await world.Lab.MailboxAsync(world.Tenant, world.Domain, "info@mail.test");
        await world.Lab.GrantAsync(world.Tenant, shared, world.Anna, 1);

        var mailboxes = await world.Store.ListAsync(world.Tenant, world.Anna, Ct);
        Assert.Equal(["anna@mail.test", "info@mail.test"], mailboxes.Select(x => x.Address!).Order(StringComparer.Ordinal));
        Assert.Equal(2, (await world.Store.OpenFolderAsync(world.Context, inbox, claimRecent: false, Ct)).RecentMessages);
        await world.Store.OpenFolderAsync(world.Context, inbox, claimRecent: true, Ct);
        Assert.Equal(0, (await world.Store.OpenFolderAsync(world.Context, inbox, claimRecent: false, Ct)).RecentMessages);

        var structures = await world.Store.GetStructuresAsync(world.Context, inbox, [2, 1, 99], Ct);
        Assert.Equal([1L, 2L], structures.Keys.Order());
        Assert.Contains("Subject: First", Encoding.UTF8.GetString(structures[1].HeaderBlock));
        Assert.Equal(MailStoreFailure.Invalid, await Refusal(() =>
            world.Store.GetStructuresAsync(world.Context, inbox, Enumerable.Range(1, 101).Select(x => (long)x).ToArray(), Ct)));

        Assert.Equal(new long[] { 1 }, await world.Store.SearchAsync(world.Context, inbox, new(Body: "ALPHA"), Ct));
        Assert.Equal(new long[] { 2 }, await world.Store.SearchAsync(world.Context, inbox, new(AfterUid: 1), Ct));

        Assert.Equal(26_214_400, await world.Store.GetAppendLimitAsync(world.Context, Ct));
        await world.Lab.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,max_message_bytes) VALUES ('{world.Tenant}',2097152)");
        Assert.Equal(2_097_152, await world.Store.GetAppendLimitAsync(world.Context, Ct));
    }

    [Fact]
    public async Task A_waiting_reader_is_woken_by_a_change_and_times_out_without_one()
    {
        await using var world = await WorldAsync();
        var inbox = await world.FolderAsync("INBOX");
        var known = (await world.Store.OpenFolderAsync(world.Context, inbox, false, Ct)).HighestModSeq;
        Assert.Equal(known, await world.Store.WaitForChangeAsync(world.Context, known, TimeSpan.FromMilliseconds(200), Ct));
        var waiting = world.Store.WaitForChangeAsync(world.Context, known, TimeSpan.FromSeconds(60), Ct);
        var appended = await world.AppendAsync(inbox);
        Assert.Equal(appended.ModSeq, await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        // Without a notification the change is still found by looking again.
        var unannounced = world.Store.WaitForChangeAsync(world.Context, appended.ModSeq, TimeSpan.FromSeconds(60), Ct);
        await Task.Delay(500, Ct);
        await world.Lab.ExecuteAsync("UPDATE mail_mailboxes SET modseq=modseq+1");
        Assert.Equal(appended.ModSeq + 1, await unannounced.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }
}
