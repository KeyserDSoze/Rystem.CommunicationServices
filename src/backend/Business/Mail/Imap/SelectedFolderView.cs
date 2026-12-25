using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Business.Mail.Imap;

/// <summary>Something the client has to be told: an expunged sequence number, a new count or new flags.</summary>
public abstract record ViewUpdate
{
    public sealed record Expunged(int Sequence) : ViewUpdate;
    public sealed record Exists(int Count) : ViewUpdate;
    public sealed record Changed(int Sequence, MessageState Message) : ViewUpdate;
}

/// <summary>What one session knows of its selected folder (009-FR-017): identifiers in sequence order and the flags it
/// last told. A message leaves only when the client is told, so numbers keep their meaning (009-AC-06).</summary>
public sealed class SelectedFolderView
{
    private readonly List<MessageState> messages;
    private readonly HashSet<long> recent;
    private readonly HashSet<long> vanishing = [];

    public SelectedFolderView(IEnumerable<MessageState> states, long highestModSeq, IEnumerable<long> recent)
    {
        messages = states.ToList();
        HighestModSeq = highestModSeq;
        this.recent = recent.Where(x => SequenceOf(x) > 0).ToHashSet();
    }

    public int Count => messages.Count;
    public long HighestModSeq { get; private set; }
    public int RecentCount => recent.Count;
    public long LargestUid => messages.Count == 0 ? 0 : messages[^1].Uid;

    public MessageState this[int sequence] => messages[sequence - 1];

    public int SequenceOf(long uid)
    {
        var index = IndexFrom(uid);
        return index < messages.Count && messages[index].Uid == uid ? index + 1 : 0;
    }

    public bool IsRecent(long uid) => recent.Contains(uid);

    public void AddRecent(IEnumerable<long> uids) => recent.UnionWith(uids.Where(x => SequenceOf(x) > 0));

    /// <returns>The identifiers a set names, ascending; null when a sequence number does not exist.</returns>
    public IReadOnlyList<long>? Resolve(UidSet set, bool uid)
    {
        var chosen = new List<long>();
        var next = 0;
        // In order of their start, so that ranges which repeat or overlap cost one pass over the folder.
        foreach (var (low, high) in set.Ranges(uid ? LargestUid : Count).OrderBy(x => x.Low))
        {
            if (!uid && (low < 1 || high > Count)) return null;
            var i = Math.Max(next, uid ? IndexFrom(low) : (int)low - 1);
            for (; i < messages.Count && (uid ? messages[i].Uid <= high : i < high); i++) chosen.Add(messages[i].Uid);
            next = Math.Max(next, i);
        }
        return chosen;
    }

    /// <returns>What a set names, sequence numbers or identifiers, held as ranges so that its size does not depend on
    /// the folder; null when a sequence number does not exist.</returns>
    public NumberRanges? Matcher(UidSet set, bool uid)
    {
        var ranges = set.Ranges(uid ? LargestUid : Count).ToArray();
        if (!uid && ranges.Any(x => x.Low < 1 || x.High > Count)) return null;
        return new(ranges);
    }

    /// <param name="expunge">Whether EXPUNGE may be sent now (RFC 3501 7.4.1); otherwise it waits.</param>
    public IReadOnlyList<ViewUpdate> Apply(IReadOnlyList<MessageState> changed, IReadOnlyList<long> vanished, long modSeq,
        bool expunge)
    {
        var updates = new List<ViewUpdate>();
        vanishing.UnionWith(vanished.Where(x => SequenceOf(x) > 0));
        var gone = vanished.ToHashSet();
        if (expunge && vanishing.Count > 0)
        {
            // One pass: each message is numbered as it is once those before it have left.
            var kept = 0;
            for (var i = 0; i < messages.Count; i++)
            {
                if (!vanishing.Contains(messages[i].Uid))
                {
                    messages[kept++] = messages[i];
                    continue;
                }
                recent.Remove(messages[i].Uid);
                updates.Add(new ViewUpdate.Expunged(kept + 1));
            }
            messages.RemoveRange(kept, messages.Count - kept);
            vanishing.Clear();
        }
        var flags = new List<long>();
        var added = 0;
        foreach (var entry in changed.OrderBy(x => x.Uid))
        {
            if (gone.Contains(entry.Uid) || vanishing.Contains(entry.Uid)) continue;
            var sequence = SequenceOf(entry.Uid);
            if (sequence == 0)
            {
                // Identifiers only grow: anything lower and unknown has already left.
                if (entry.Uid <= LargestUid) continue;
                messages.Add(entry);
                added++;
            }
            else if (Differs(messages[sequence - 1], entry))
            {
                messages[sequence - 1] = entry;
                flags.Add(entry.Uid);
            }
        }
        if (added > 0) updates.Add(new ViewUpdate.Exists(Count));
        updates.AddRange(flags.Select(uid => new ViewUpdate.Changed(SequenceOf(uid), messages[SequenceOf(uid) - 1])));
        HighestModSeq = Math.Max(HighestModSeq, modSeq);
        return updates;
    }

    /// <summary>Takes over changes this session made and has already answered.</summary>
    public void Record(IEnumerable<MessageState> own)
    {
        foreach (var entry in own)
            if (SequenceOf(entry.Uid) is var sequence and > 0) messages[sequence - 1] = entry;
    }

    private static bool Differs(MessageState known, MessageState entry) => known.Flags != entry.Flags ||
        !known.Keywords.Order(StringComparer.Ordinal).SequenceEqual(entry.Keywords.Order(StringComparer.Ordinal));

    private int IndexFrom(long uid)
    {
        int low = 0, high = messages.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (messages[middle].Uid < uid) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}

/// <summary>The numbers of a sequence set as sorted ranges that do not overlap.</summary>
public sealed class NumberRanges
{
    private readonly (long Low, long High)[] ranges;

    internal NumberRanges((long Low, long High)[] given)
    {
        Array.Sort(given);
        var count = 0;
        foreach (var range in given)
        {
            if (count > 0 && range.Low <= given[count - 1].High + 1)
                given[count - 1].High = Math.Max(given[count - 1].High, range.High);
            else given[count++] = range;
        }
        ranges = given[..count];
    }

    public bool Contains(long number)
    {
        int low = 0, high = ranges.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ranges[middle].High < number) low = middle + 1;
            else high = middle;
        }
        return low < ranges.Length && ranges[low].Low <= number;
    }
}
