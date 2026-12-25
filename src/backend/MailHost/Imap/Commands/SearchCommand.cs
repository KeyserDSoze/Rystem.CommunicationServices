using System.Text;
using MimeKit.Utils;
using Rystem.CommunicationServices.Business.Mail.Imap;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>SEARCH with the keys of RFC 3501. The body index of the store answers BODY and TEXT; the rest is decided
/// from the entries and their headers, a page at a time.</summary>
internal sealed partial class ImapSession
{
    private sealed record Candidate(MailEntry Entry, int Sequence, bool Recent, IReadOnlyList<(string Name, string Value)> Header)
    {
        public override string ToString() => "Candidate [redacted]";
    }

    // Each text is looked for in every body of the folder.
    private const int MaximumTexts = 10;

    private static IEnumerable<ImapSearchKey> Keys(ImapSearchKey key) => key.Keys.SelectMany(Keys).Prepend(key);

    private async Task SearchAsync(string tag, ImapCommand command)
    {
        var current = selection!;
        var search = command.Search!;
        var keys = Keys(search).ToArray();
        if (keys.Where(x => x.Op is ImapSearchOp.Body or ImapSearchOp.Text && x.Value.Length > 0).Distinct().Count() > MaximumTexts)
        {
            await NoAsync(tag, "[LIMIT] Too many texts to search for");
            return;
        }
        var needsHeader = keys.Any(x => x.Op is ImapSearchOp.To or ImapSearchOp.Cc or ImapSearchOp.Bcc or ImapSearchOp.Header
            or ImapSearchOp.SentBefore or ImapSearchOp.SentOn or ImapSearchOp.SentSince or ImapSearchOp.Text);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(Options.SearchTimeout);
        var sets = new Dictionary<ImapSearchKey, NumberRanges>();
        var texts = new Dictionary<ImapSearchKey, HashSet<long>>();
        var found = new List<long>();
        try
        {
            foreach (var key in keys)
            {
                if (key.Op is ImapSearchOp.Uid or ImapSearchOp.Sequence && !sets.ContainsKey(key))
                {
                    if (current.View.Matcher(key.Set!, key.Op == ImapSearchOp.Uid) is not { } named)
                    {
                        await BadAsync(tag, "No such sequence number");
                        return;
                    }
                    sets[key] = named;
                }
                else if (key.Op is ImapSearchOp.Body or ImapSearchOp.Text && key.Value.Length > 0 && !texts.ContainsKey(key))
                    texts[key] = await IndexedAsync(key, budget.Token);
            }
            var view = Enumerable.Range(1, current.View.Count).Select(x => current.View[x].Uid).ToArray();
            foreach (var page in view.Chunk(needsHeader ? FetchBatch : PageSize))
            {
                var entries = await EntriesAsync(page);
                var headers = needsHeader ? await Store.GetStructuresAsync(current.Context, current.Folder, page, budget.Token) : null;
                foreach (var uid in page)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (!entries.TryGetValue(uid, out var entry)) continue;
                    IReadOnlyList<(string, string)> header = headers is not null && headers.TryGetValue(uid, out var stored)
                        ? MimeLayout.Fields(stored.HeaderBlock)
                            .Select(x => (x.Name, Rfc2047.DecodeText(Encoding.UTF8.GetBytes(x.Value)))).ToArray()
                        : [];
                    var candidate = new Candidate(entry, current.View.SequenceOf(uid), current.View.IsRecent(uid), header);
                    if (Matches(search, candidate, sets, texts)) found.Add(command.Uid ? uid : candidate.Sequence);
                }
            }
        }
        catch (Exception) when (budget.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            await NoAsync(tag, "[LIMIT] The search took too long");
            return;
        }
        response.Raw("* SEARCH");
        streaming = true;
        foreach (var number in found)
        {
            response.Raw($" {number}");
            if (response.Length > ContentChunk) await SendAsync();
        }
        response.End();
        await SendAsync();
        streaming = false;
        await CompleteAsync(tag, (command.Uid ? "UID " : "") + "SEARCH completed", expunge: command.Uid);
    }

    private async Task<HashSet<long>> IndexedAsync(ImapSearchKey key, CancellationToken ct)
    {
        var hits = new HashSet<long>();
        long after = 0;
        IReadOnlyList<long> page;
        do
        {
            var query = key.Op == ImapSearchOp.Body ? new MailQuery(Body: key.Value, AfterUid: after)
                : new MailQuery(Text: key.Value, AfterUid: after);
            page = await Store.SearchAsync(selection!.Context, selection.Folder, query, ct);
            hits.UnionWith(page);
            if (page.Count > 0) after = page[^1];
        }
        while (page.Count == PageSize);
        return hits;
    }

    private static bool Matches(ImapSearchKey key, Candidate candidate, IReadOnlyDictionary<ImapSearchKey, NumberRanges> sets,
        IReadOnlyDictionary<ImapSearchKey, HashSet<long>> texts)
    {
        var entry = candidate.Entry;
        bool Has(MessageFlags flag) => entry.Flags.HasFlag(flag);
        bool Contains(string? text) => text is not null && text.Contains(key.Value, StringComparison.OrdinalIgnoreCase);
        bool Field(string name) => candidate.Header.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && Contains(x.Value));
        var received = DateOnly.FromDateTime(entry.InternalDate.UtcDateTime);
        // The day of the Date header as written, whatever its zone (RFC 3501 6.4.4).
        DateOnly? Sent() => candidate.Header.FirstOrDefault(x => x.Name.Equals("Date", StringComparison.OrdinalIgnoreCase)).Value
            is { } value && DateUtils.TryParse(value, out var date) ? DateOnly.FromDateTime(date.DateTime) : null;

        return key.Op switch
        {
            ImapSearchOp.And => key.Keys.All(x => Matches(x, candidate, sets, texts)),
            ImapSearchOp.Or => key.Keys.Any(x => Matches(x, candidate, sets, texts)),
            ImapSearchOp.Not => !Matches(key.Keys[0], candidate, sets, texts),
            ImapSearchOp.All => true,
            ImapSearchOp.Answered => Has(MessageFlags.Answered),
            ImapSearchOp.Unanswered => !Has(MessageFlags.Answered),
            ImapSearchOp.Deleted => Has(MessageFlags.Deleted),
            ImapSearchOp.Undeleted => !Has(MessageFlags.Deleted),
            ImapSearchOp.Draft => Has(MessageFlags.Draft),
            ImapSearchOp.Undraft => !Has(MessageFlags.Draft),
            ImapSearchOp.Flagged => Has(MessageFlags.Flagged),
            ImapSearchOp.Unflagged => !Has(MessageFlags.Flagged),
            ImapSearchOp.Seen => Has(MessageFlags.Seen),
            ImapSearchOp.Unseen => !Has(MessageFlags.Seen),
            ImapSearchOp.Recent => candidate.Recent,
            ImapSearchOp.New => candidate.Recent && !Has(MessageFlags.Seen),
            ImapSearchOp.Old => !candidate.Recent,
            ImapSearchOp.Keyword => entry.Keywords.Contains(key.Value, StringComparer.OrdinalIgnoreCase),
            ImapSearchOp.Unkeyword => !entry.Keywords.Contains(key.Value, StringComparer.OrdinalIgnoreCase),
            ImapSearchOp.From => Contains(entry.Sender),
            ImapSearchOp.Subject => Contains(entry.Subject),
            ImapSearchOp.To => Field("To"),
            ImapSearchOp.Cc => Field("Cc"),
            ImapSearchOp.Bcc => Field("Bcc"),
            ImapSearchOp.Header => Field(key.Field),
            ImapSearchOp.Body => key.Value.Length == 0 || texts[key].Contains(entry.Uid),
            ImapSearchOp.Text => key.Value.Length == 0 || texts[key].Contains(entry.Uid) ||
                candidate.Header.Any(x => Contains(x.Name + ": " + x.Value)),
            ImapSearchOp.Before => received < key.Date,
            ImapSearchOp.On => received == key.Date,
            ImapSearchOp.Since => received >= key.Date,
            ImapSearchOp.SentBefore => Sent() is { } day && day < key.Date,
            ImapSearchOp.SentOn => Sent() == key.Date,
            ImapSearchOp.SentSince => Sent() is { } day && day >= key.Date,
            ImapSearchOp.Larger => entry.Size > key.Number,
            ImapSearchOp.Smaller => entry.Size < key.Number,
            ImapSearchOp.Uid => sets[key].Contains(entry.Uid),
            ImapSearchOp.Sequence => sets[key].Contains(candidate.Sequence),
            _ => false
        };
    }
}
