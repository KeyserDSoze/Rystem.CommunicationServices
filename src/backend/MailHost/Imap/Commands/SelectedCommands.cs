using Rystem.CommunicationServices.Business.Mail.Imap;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.MailHost.Smtp;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>The selected folder: what the session knows of it, what it tells, and the commands that change it.</summary>
internal sealed partial class ImapSession
{
    private const int PageSize = 10_000, BufferedBytes = 128 * 1024;

    private sealed class Selection(Target target, SelectedFolderView view, bool readOnly, IMailboxSubscription subscription)
        : IDisposable
    {
        public MailAccessContext Context => target.Context;
        public Guid Folder => target.Folder.Id;
        public SelectedFolderView View => view;
        public bool ReadOnly => readOnly;
        public IMailboxSubscription Subscription => subscription;
        public void Dispose() => subscription.Dispose();
    }

    private Selection? selection;
    private bool Selected => selection is not null;

    private void Deselect()
    {
        selection?.Dispose();
        selection = null;
    }

    private async Task<IReadOnlyList<MessageState>> StatesAsync(MailAccessContext context, Guid folder)
    {
        var all = new List<MessageState>();
        IReadOnlyList<MessageState> page;
        do all.AddRange(page = await Store.ListStatesAsync(context, folder, all.Count == 0 ? 0 : all[^1].Uid, cancel));
        while (page.Count == PageSize);
        return all;
    }

    /// <summary>The entries of the given identifiers that still exist.</summary>
    private async Task<Dictionary<long, MailEntry>> EntriesAsync(IReadOnlyList<long> uids)
    {
        var found = new Dictionary<long, MailEntry>(uids.Count);
        foreach (var set in ImapSets.Split(uids))
            foreach (var entry in await Store.ListEntriesAsync(selection!.Context, selection.Folder, set, 0, PageSize, cancel))
                found[entry.Uid] = entry;
        return found;
    }

    private async Task SelectAsync(string tag, ImapCommand command)
    {
        Deselect();
        var target = await RequireAsync(command.Mailbox);
        var readOnly = command.Verb == ImapVerb.Examine || !target.Account.Writable;
        // Listening starts before looking, so that no change falls between.
        var subscription = server.Notifications.Subscribe(target.Context.MailboxId);
        try
        {
            var snapshot = await Store.OpenFolderAsync(target.Context, target.Folder.Id, claimRecent: !readOnly, cancel);
            var view = new SelectedFolderView(await StatesAsync(target.Context, target.Folder.Id), snapshot.HighestModSeq,
                snapshot.Recent);
            await UntaggedAsync("FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)");
            await UntaggedAsync(readOnly ? "OK [PERMANENTFLAGS ()] Read only"
                : "OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft \\*)] Flags kept");
            await UntaggedAsync(view.Count + " EXISTS");
            await UntaggedAsync(view.RecentCount + " RECENT");
            var unseen = 0;
            while (unseen < view.Count && view[unseen + 1].Flags.HasFlag(MessageFlags.Seen)) unseen++;
            if (unseen < view.Count) await UntaggedAsync($"OK [UNSEEN {unseen + 1}] First unseen");
            await UntaggedAsync($"OK [UIDVALIDITY {snapshot.UidValidity}] UIDs are valid");
            await UntaggedAsync($"OK [UIDNEXT {Math.Max(snapshot.UidNext, view.LargestUid + 1)}] Predicted next UID");
            selection = new(target, view, readOnly, subscription);
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
        await OkAsync(tag, (readOnly ? "[READ-ONLY] " : "[READ-WRITE] ") + command.Verb.ToString().ToUpperInvariant() + " completed");
    }

    /// <summary>Tells the client what changed since it was last told. A folder or a right that is gone ends the
    /// session.</summary>
    private async Task AnnounceAsync(bool expunge)
    {
        var current = selection!;
        current.Subscription.Reset();
        IReadOnlyList<ViewUpdate> updates;
        try
        {
            var changes = await Store.ChangesSinceAsync(current.Context, current.Folder, current.View.HighestModSeq, cancel);
            IReadOnlyList<MessageState> changed = changes.Changed.Select(x => x.State).ToArray();
            var vanished = changes.Vanished;
            if (changed.Count >= PageSize)
            {
                // Too much to take incrementally: compare with everything there is.
                changed = await StatesAsync(current.Context, current.Folder);
                var present = changed.Select(x => x.Uid).ToHashSet();
                vanished = Enumerable.Range(1, current.View.Count).Select(x => current.View[x].Uid).Where(x => !present.Contains(x)).ToArray();
            }
            updates = current.View.Apply(changed, vanished, changes.HighestModSeq, expunge);
            if (!current.ReadOnly && updates.OfType<ViewUpdate.Exists>().Any())
                current.View.AddRecent((await Store.OpenFolderAsync(current.Context, current.Folder, claimRecent: true, cancel)).Recent);
        }
        catch (MailStoreException ex) when (ex.Failure is MailStoreFailure.NotFound or MailStoreFailure.Denied)
        {
            throw new Ending("folder_gone", "The selected mailbox is no longer available");
        }
        await TellAsync(updates);
    }

    private async Task TellAsync(IReadOnlyList<ViewUpdate> updates)
    {
        foreach (var update in updates)
            switch (update)
            {
                case ViewUpdate.Expunged gone:
                    await UntaggedAsync(gone.Sequence + " EXPUNGE");
                    break;
                case ViewUpdate.Exists exists:
                    await UntaggedAsync(exists.Count + " EXISTS");
                    await UntaggedAsync(selection!.View.RecentCount + " RECENT");
                    break;
                case ViewUpdate.Changed changed:
                    response.Raw($"* {changed.Sequence} FETCH (");
                    Flags(changed.Message.Uid, changed.Message.Flags, changed.Message.Keywords);
                    response.Raw(")").End();
                    await SendAsync();
                    break;
            }
    }

    private void Flags(long uid, MessageFlags flags, IReadOnlyList<string> keywords)
    {
        var names = new List<string>();
        if (flags.HasFlag(MessageFlags.Answered)) names.Add("\\Answered");
        if (flags.HasFlag(MessageFlags.Flagged)) names.Add("\\Flagged");
        if (flags.HasFlag(MessageFlags.Seen)) names.Add("\\Seen");
        if (flags.HasFlag(MessageFlags.Deleted)) names.Add("\\Deleted");
        if (flags.HasFlag(MessageFlags.Draft)) names.Add("\\Draft");
        if (selection!.View.IsRecent(uid)) names.Add("\\Recent");
        // Only what is an atom is ever written without quotes.
        names.AddRange(Keywords.Normalize(keywords) ?? []);
        response.Raw("FLAGS (" + string.Join(' ', names) + ")");
    }

    /// <summary>The end of a command: pending changes are told when something changed, then the tagged answer.</summary>
    private async Task CompleteAsync(string tag, string text, bool expunge)
    {
        if (selection is not null && selection.Subscription.Changed.IsCompleted) await AnnounceAsync(expunge);
        await OkAsync(tag, text);
    }

    private async Task SelectedCommandAsync(string tag, ImapCommand command)
    {
        var current = selection!;
        switch (command.Verb)
        {
            case ImapVerb.Unselect:
                Deselect();
                await OkAsync(tag, "UNSELECT completed");
                return;
            case ImapVerb.Close:
                if (!current.ReadOnly) await RemoveDeletedAsync(null);
                Deselect();
                await OkAsync(tag, "CLOSE completed");
                return;
            case ImapVerb.Expunge:
                {
                    if (current.ReadOnly) throw new MailStoreException(MailStoreFailure.Denied);
                    var removed = await RemoveDeletedAsync(command.Set is null ? null : current.View.Resolve(command.Set, uid: true));
                    await TellAsync(current.View.Apply([], removed, current.View.HighestModSeq, expunge: true));
                    await CompleteAsync(tag, (command.Uid ? "UID " : "") + "EXPUNGE completed", expunge: true);
                    return;
                }
        }
        // The rest name messages; a search only names them inside its keys.
        IReadOnlyList<long> uids = [];
        if (command.Set is not null)
        {
            if (current.View.Resolve(command.Set, command.Uid) is not { } named)
            {
                await BadAsync(tag, "No such sequence number");
                return;
            }
            uids = named;
        }
        switch (command.Verb)
        {
            case ImapVerb.Fetch:
                await FetchAsync(tag, command, uids);
                break;
            case ImapVerb.Search:
                await SearchAsync(tag, command);
                break;
            case ImapVerb.Store:
                await StoreAsync(tag, command, uids);
                break;
            case ImapVerb.Copy or ImapVerb.Move:
                await TransferAsync(tag, command, uids);
                break;
        }
    }

    /// <param name="only">The identifiers to consider, or all.</param>
    /// <returns>The identifiers removed.</returns>
    private async Task<IReadOnlyList<long>> RemoveDeletedAsync(IReadOnlyList<long>? only)
    {
        var current = selection!;
        var removed = new List<long>();
        if (only is not null)
            foreach (var set in ImapSets.Split(only))
                removed.AddRange(await Store.ExpungeAsync(current.Context, current.Folder, set, cancel));
        else
        {
            IReadOnlyList<long> batch;
            do removed.AddRange(batch = await Store.ExpungeAsync(current.Context, current.Folder, null, cancel));
            while (batch.Count == PageSize);
        }
        return removed;
    }

    private async Task StoreAsync(string tag, ImapCommand command, IReadOnlyList<long> uids)
    {
        var current = selection!;
        if (current.ReadOnly) throw new MailStoreException(MailStoreFailure.Denied);
        var store = command.Store!;
        if (store.Keywords.Count > Keywords.Maximum) throw new MailStoreException(MailStoreFailure.LimitReached);
        var change = store.Mode switch
        {
            ImapStoreMode.Add => FlagChange.Add,
            ImapStoreMode.Remove => FlagChange.Remove,
            _ => FlagChange.Replace
        };
        var missing = false;
        foreach (var set in ImapSets.Split(uids))
        {
            cancel.ThrowIfCancellationRequested();
            var updated = (await Store.SetFlagsAsync(current.Context, current.Folder, set, change, store.Flags, store.Keywords,
                null, cancel)).Updated;
            if (store.Silent)
            {
                // What this command did is taken as known; anything else still differs and will be told.
                current.View.Record(updated.Select(x => Expected(x, store)).OfType<MessageState>().ToArray());
                continue;
            }
            var entries = (await Store.ListEntriesAsync(current.Context, current.Folder, set, 0, PageSize, cancel)).ToArray();
            current.View.Record(entries.Select(x => x.State));
            foreach (var entry in entries)
            {
                var sequence = current.View.SequenceOf(entry.Uid);
                if (sequence == 0) continue;
                response.Raw($"* {sequence} FETCH (");
                Flags(entry.Uid, entry.Flags, entry.Keywords);
                response.Raw(command.Uid ? $" UID {entry.Uid})" : ")").End();
                await SendAsync();
            }
            missing |= entries.Length < set.Ranges(current.View.LargestUid).Sum(x => x.High - x.Low + 1) && !command.Uid;
        }
        await CompleteAsync(tag, (missing ? "[EXPUNGEISSUED] " : "") + "STORE completed", expunge: command.Uid);
    }

    private MessageState? Expected(MailEntry entry, ImapStore store)
    {
        var sequence = selection!.View.SequenceOf(entry.Uid);
        if (sequence == 0) return null;
        var known = selection.View[sequence];
        var flags = store.Mode switch
        {
            ImapStoreMode.Add => known.Flags | store.Flags,
            ImapStoreMode.Remove => known.Flags & ~store.Flags,
            _ => store.Flags
        };
        var keywords = store.Mode switch
        {
            ImapStoreMode.Add => known.Keywords.Union(store.Keywords, StringComparer.OrdinalIgnoreCase).ToArray(),
            ImapStoreMode.Remove => known.Keywords.Except(store.Keywords, StringComparer.OrdinalIgnoreCase).ToArray(),
            _ => store.Keywords
        };
        return entry.State with { Flags = flags, Keywords = keywords };
    }

    private async Task TransferAsync(string tag, ImapCommand command, IReadOnlyList<long> uids)
    {
        var current = selection!;
        var move = command.Verb == ImapVerb.Move;
        var name = (command.Uid ? "UID " : "") + (move ? "MOVE" : "COPY");
        if (await ResolveAsync(command.Mailbox) is not { } target)
        {
            await NoAsync(tag, "[TRYCREATE] No such mailbox");
            return;
        }
        if (move && current.ReadOnly || !target.Account.Writable) throw new MailStoreException(MailStoreFailure.Denied);
        var sameMailbox = target.Context.MailboxId == current.Context.MailboxId;
        if (move && sameMailbox && target.Folder.Id == current.Folder) throw new MailStoreException(MailStoreFailure.Invalid);
        var pairs = new List<(long Source, long Target)>();
        long validity = 0;
        try
        {
            if (sameMailbox)
                foreach (var set in ImapSets.Split(uids))
                {
                    var mapping = move
                        ? await Store.MoveAsync(current.Context, current.Folder, set, target.Folder.Id, cancel)
                        : await Store.CopyAsync(current.Context, current.Folder, set, target.Folder.Id, cancel);
                    validity = mapping.UidValidity;
                    pairs.AddRange(mapping.Uids);
                }
            else
            {
                validity = await CrossMailboxAsync(uids, target, pairs);
                if (move)
                    foreach (var set in ImapSets.Split(pairs.Select(x => x.Source).ToArray()))
                    {
                        await Store.SetFlagsAsync(current.Context, current.Folder, set, FlagChange.Add, MessageFlags.Deleted, [], null, cancel);
                        await Store.ExpungeAsync(current.Context, current.Folder, set, cancel);
                    }
            }
        }
        catch (Exception) when (!move && pairs.Count > 0 && !abort.IsCancellationRequested)
        {
            // A COPY that fails leaves the destination as it was (RFC 3501 6.4.7).
            await DiscardAsync(target, pairs.Select(x => x.Target).ToArray());
            throw;
        }
        var code = pairs.Count == 0 ? ""
            : $"[COPYUID {validity} {ImapSets.Format(pairs.Select(x => x.Source).ToArray())} {ImapSets.Format(pairs.Select(x => x.Target).ToArray())}] ";
        if (!move)
        {
            // Copies into the selected folder are told at once.
            if (target.Folder.Id == current.Folder) await AnnounceAsync(expunge: command.Uid);
            await CompleteAsync(tag, code + name + " completed", expunge: command.Uid);
            return;
        }
        if (code.Length > 0) await UntaggedAsync("OK " + code + "Moved");
        await TellAsync(current.View.Apply([], pairs.Select(x => x.Source).ToArray(), current.View.HighestModSeq, expunge: true));
        await CompleteAsync(tag, name + " completed", expunge: true);
    }

    // The store copies within a mailbox; between two, each message is read and appended again.
    private async Task<long> CrossMailboxAsync(IReadOnlyList<long> uids, Target target, List<(long, long)> pairs)
    {
        var current = selection!;
        long validity = 0;
        var copied = new List<(long, long)>();
        try
        {
            foreach (var batch in uids.Chunk(FetchBatch))
            {
                var entries = await EntriesAsync(batch);
                foreach (var uid in batch)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!entries.TryGetValue(uid, out var entry)) continue;
                    using var room = entry.Size > BufferedBytes
                        ? server.Uploads.Reserve(identity!.PrincipalId, entry.Size)
                            ?? throw new MailStoreException(MailStoreFailure.LimitReached)
                        : null;
                    using var buffer = new MessageBuffer(BufferedBytes, Options.BufferDirectory);
                    await using (var content = await Store.OpenContentAsync(current.Context, current.Folder, uid, 0, cancel))
                    {
                        int read;
                        while ((read = await content.ReadAsync(buffer.GetMemory(), cancel)) > 0) buffer.Advance(read);
                    }
                    if (buffer.Failed) throw new IOException("The message could not be buffered.");
                    await using var view = buffer.OpenRead();
                    var appended = await Store.AppendAsync(target.Context, target.Folder.Id,
                        new(view, entry.Flags, entry.Keywords, entry.InternalDate), cancel);
                    validity = appended.UidValidity;
                    copied.Add((uid, appended.Uid));
                }
            }
        }
        catch (Exception) when (!abort.IsCancellationRequested)
        {
            await DiscardAsync(target, copied.Select(x => x.Item2).ToArray());
            throw;
        }
        pairs.AddRange(copied);
        return validity;
    }

    private async Task DiscardAsync(Target target, IReadOnlyList<long> uids)
    {
        foreach (var set in ImapSets.Split(uids))
        {
            await Store.SetFlagsAsync(target.Context, target.Folder.Id, set, FlagChange.Add, MessageFlags.Deleted, [], null, abort);
            await Store.ExpungeAsync(target.Context, target.Folder.Id, set, abort);
        }
    }
}
