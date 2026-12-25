using Rystem.CommunicationServices.Business.Mail.Imap;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>The sequence numbers of one session (009-AC-06): they move only when the client is told.</summary>
public sealed class SelectedFolderViewTests
{
    private static MessageState Entry(long uid, MessageFlags flags = MessageFlags.None, long modSeq = 1, params string[] keywords) =>
        new(uid, modSeq, flags, keywords);

    private static SelectedFolderView View(params long[] uids) => new(uids.Select(x => Entry(x)), 10, []);

    private static string Show(IReadOnlyList<ViewUpdate> updates) => string.Join(" ", updates.Select(x => x switch
    {
        ViewUpdate.Expunged e => $"expunge:{e.Sequence}",
        ViewUpdate.Exists e => $"exists:{e.Count}",
        ViewUpdate.Changed c => $"fetch:{c.Sequence}:{c.Message.Uid}:{c.Message.Flags}",
        _ => "?"
    }));

    [Fact]
    public void Sequence_and_unique_identifiers_resolve_both_ways()
    {
        var view = View(2, 5, 9, 11);
        Assert.Equal((4, 11L, 5L, 2, 0), (view.Count, view.LargestUid, view[2].Uid, view.SequenceOf(5), view.SequenceOf(6)));
        Assert.Equal([5L, 9L, 11L], view.Resolve(UidSet.Parse("2:*")!, uid: false));
        Assert.Equal([2L, 11L], view.Resolve(UidSet.Parse("4,1,1")!, uid: false));
        Assert.Null(view.Resolve(UidSet.Parse("5")!, uid: false));
        Assert.Null(view.Resolve(UidSet.Parse("1:6")!, uid: false));
        Assert.Equal([5L, 9L], view.Resolve(UidSet.Parse("3:10")!, uid: true));
        Assert.Equal([11L], view.Resolve(UidSet.Parse("500:*")!, uid: true));
        Assert.Empty(view.Resolve(UidSet.Parse("3:4")!, uid: true)!);
        Assert.Empty(View().Resolve(UidSet.Parse("1:*")!, uid: true)!);
        Assert.Null(View().Resolve(UidSet.Parse("*")!, uid: false));
    }

    [Fact]
    public void Expunges_are_held_until_they_may_be_said_and_numbers_stay_meanwhile()
    {
        var view = View(1, 2, 3, 4);
        var updates = view.Apply([Entry(4, MessageFlags.Seen, 12), Entry(5, modSeq: 12)], [2, 3], 12, expunge: false);
        Assert.Equal("exists:5 fetch:4:4:Seen", Show(updates));
        Assert.Equal((5, 12L, 3L), (view.Count, view.HighestModSeq, view[3].Uid));
        // A change of a message that is already gone is not told.
        Assert.Equal("", Show(view.Apply([], [], 13, expunge: false)));

        Assert.Equal("expunge:2 expunge:2", Show(view.Apply([], [], 13, expunge: true)));
        Assert.Equal((3, 4L), (view.Count, view[2].Uid));
    }

    [Fact]
    public void Expunges_come_before_the_new_count_and_the_flags()
    {
        var view = View(1, 2, 3);
        Assert.Equal("expunge:1 exists:3 fetch:1:2:Flagged",
            Show(view.Apply([Entry(2, MessageFlags.Flagged, 11), Entry(7, modSeq: 11)], [1, 99], 11, expunge: true)));
        // What was added and removed between two looks is never mentioned.
        Assert.Equal("", Show(view.Apply([Entry(8, modSeq: 12)], [8], 12, expunge: true)));
    }

    [Fact]
    public void Only_real_flag_changes_are_told_and_own_changes_are_not_repeated()
    {
        var view = View(1, 2);
        Assert.Equal("", Show(view.Apply([Entry(1, modSeq: 11)], [], 11, expunge: true)));
        view.Record([Entry(1, MessageFlags.Seen, 12)]);
        Assert.Equal("", Show(view.Apply([Entry(1, MessageFlags.Seen, 12)], [], 12, expunge: true)));
        Assert.Equal("fetch:1:1:Seen", Show(view.Apply([Entry(1, MessageFlags.Seen, 13, "work")], [], 13, expunge: true)));
    }

    [Fact]
    public void Recent_messages_are_those_this_session_claimed()
    {
        var view = new SelectedFolderView([Entry(1), Entry(2)], 1, [2]);
        Assert.Equal((1, false, true), (view.RecentCount, view.IsRecent(1), view.IsRecent(2)));
        view.Apply([Entry(3, modSeq: 2)], [], 2, expunge: true);
        view.AddRecent([3, 50]);
        Assert.Equal((2, true), (view.RecentCount, view.IsRecent(3)));
        view.Apply([], [2], 3, expunge: true);
        Assert.Equal(1, view.RecentCount);
    }

    [Fact]
    public void Naming_sets_in_a_search_costs_nothing_per_message()
    {
        var view = View(Enumerable.Range(1, 100_000).Select(x => (long)x).ToArray());
        var sets = Enumerable.Range(0, 100).Select(_ => UidSet.Parse("1:*")!).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();

        foreach (var set in sets) Assert.True(view.Matcher(set, uid: true)!.Contains(50_000));

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200_000);
    }

    [Fact]
    public void A_matcher_holds_exactly_what_a_set_names()
    {
        var view = View(2, 5, 9, 11);
        // Identifiers for a set of identifiers, sequence numbers for a set of sequence numbers.
        long[] Named(string set, bool uid) => Enumerable.Range(0, 20).Select(x => (long)x)
            .Where(view.Matcher(UidSet.Parse(set)!, uid)!.Contains).ToArray();
        Assert.Equal([5L, 6L, 7L, 8L, 9L], Named("8:5,6,9", uid: true));
        Assert.Equal([2L, 11L], Named("*,2,*", uid: true));
        Assert.Equal([1L, 3L, 4L], Named("4,1,3", uid: false));
        Assert.Null(view.Matcher(UidSet.Parse("5")!, uid: false));
    }

    [Fact]
    public void Expunging_many_messages_takes_one_pass()
    {
        var view = View(Enumerable.Range(1, 200_000).Select(x => (long)x).ToArray());
        var gone = Enumerable.Range(1, 100_000).Select(x => 2L * x - 1).ToArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var updates = view.Apply([], gone, 11, expunge: true);

        Assert.InRange(watch.ElapsedMilliseconds, 0, 1000);
        Assert.Equal((100_000, 100_000, 2L), (updates.Count, view.Count, view[1].Uid));
        Assert.Equal([1, 2, 3], updates.Take(3).Select(x => ((ViewUpdate.Expunged)x).Sequence));
    }
}
