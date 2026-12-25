using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>Names, folders and quota. The user's own mailbox is the personal namespace; every other mailbox they may
/// read lies under "Shared/&lt;address&gt;/" (009-FR-015).</summary>
internal sealed partial class ImapSession
{
    private const string SharedRoot = "Shared";
    private const char Delimiter = FolderName.Delimiter;

    private sealed record Account(MailAccessContext Context, MailRights Rights, string Prefix)
    {
        public bool Personal => Prefix.Length == 0;
        public bool Writable => Rights.HasFlag(MailRights.Write);
        public override string ToString() => "Account [redacted]";
    }

    private sealed record Target(Account Account, MailFolder Folder)
    {
        public MailAccessContext Context => Account.Context;
        public override string ToString() => "Target [redacted]";
    }

    /// <summary>Asked again for each command: grants can change at any time.</summary>
    private async Task<IReadOnlyList<Account>> AccountsAsync()
    {
        var mailboxes = await Store.ListAsync(identity!.TenantId, identity.PrincipalId, cancel);
        return mailboxes.Where(x => x.Rights.HasFlag(MailRights.Read) && x.Address is not null)
            .Select(x => new Account(new(identity.TenantId, identity.PrincipalId, x.MailboxId), x.Rights,
                x.Address == identity.Address ? "" : SharedRoot + Delimiter + Level(x.Address!) + Delimiter))
            .OrderBy(x => x.Prefix, StringComparer.Ordinal).ToArray();
    }

    // One level of the hierarchy from an address: the delimiter and the LIST wildcards are written as "!" and their
    // hexadecimal code. "!" is no part of an address, and is escaped all the same so that the way back is unique.
    private static string Level(string address) => address.Replace("!", "!21", StringComparison.Ordinal)
        .Replace("/", "!2f", StringComparison.Ordinal).Replace("*", "!2a", StringComparison.Ordinal)
        .Replace("%", "!25", StringComparison.Ordinal);

    private static bool Reserved(string name) => name.Equals(SharedRoot, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(SharedRoot + Delimiter, StringComparison.OrdinalIgnoreCase);

    /// <returns>The mailbox a name belongs to and the name of the folder in it, or null when there is none.</returns>
    private async Task<(Account Account, string Name)?> LocateAsync(string name)
    {
        var accounts = await AccountsAsync();
        if (!Reserved(name))
            return accounts.FirstOrDefault(x => x.Personal) is { } own && FolderName.Normalize(name) is { } local
                ? (own, local) : null;
        var parts = name.Split(Delimiter, 3);
        if (parts.Length < 3) return null;
        var prefix = SharedRoot + Delimiter + parts[1].ToLowerInvariant() + Delimiter;
        return accounts.FirstOrDefault(x => x.Prefix == prefix) is { } shared && FolderName.Normalize(parts[2]) is { } folder
            ? (shared, folder) : null;
    }

    private async Task<Target?> ResolveAsync(string name)
    {
        if (await LocateAsync(name) is not { } located) return null;
        var folders = await Store.ListFoldersAsync(located.Account.Context, cancel);
        return folders.FirstOrDefault(x => x.Name == located.Name) is { } found ? new(located.Account, found) : null;
    }

    private async Task<Target> RequireAsync(string name) =>
        await ResolveAsync(name) ?? throw new MailStoreException(MailStoreFailure.NotFound);

    private async Task MailboxCommandAsync(string tag, ImapCommand command)
    {
        switch (command.Verb)
        {
            case ImapVerb.Noop:
                if (Selected) await AnnounceAsync(expunge: true);
                await OkAsync(tag, "NOOP completed");
                break;
            case ImapVerb.Check:
                await AnnounceAsync(expunge: true);
                await OkAsync(tag, "CHECK completed");
                break;
            case ImapVerb.Select or ImapVerb.Examine:
                await SelectAsync(tag, command);
                break;
            case ImapVerb.Create:
                await CreateAsync(tag, command.Mailbox);
                break;
            case ImapVerb.Delete:
                {
                    var target = await RequireAsync(command.Mailbox);
                    await Store.DeleteFolderAsync(target.Context, target.Folder.Id, cancel);
                    await CompleteAsync(tag, "DELETE completed", expunge: true);
                    break;
                }
            case ImapVerb.Rename:
                await RenameAsync(tag, command.Mailbox, command.Argument);
                break;
            case ImapVerb.Subscribe or ImapVerb.Unsubscribe:
                {
                    var target = await RequireAsync(command.Mailbox);
                    await Store.SubscribeAsync(target.Context, target.Folder.Id, command.Verb == ImapVerb.Subscribe, cancel);
                    await CompleteAsync(tag, "Subscription changed", expunge: true);
                    break;
                }
            case ImapVerb.List or ImapVerb.Lsub:
                await ListAsync(tag, command);
                break;
            case ImapVerb.Status:
                await StatusAsync(tag, command);
                break;
            case ImapVerb.Namespace:
                {
                    var shared = (await AccountsAsync()).Any(x => !x.Personal);
                    await UntaggedAsync("NAMESPACE ((\"\" \"/\")) NIL " + (shared ? $"((\"{SharedRoot}/\" \"/\"))" : "NIL"));
                    await CompleteAsync(tag, "NAMESPACE completed", expunge: true);
                    break;
                }
            case ImapVerb.GetQuotaRoot:
                {
                    var target = await RequireAsync(command.Mailbox);
                    var root = RootOf(target.Account);
                    response.Raw("* QUOTAROOT ").Mailbox(command.Mailbox).Raw(" ").Mailbox(root).End();
                    await SendAsync();
                    await QuotaAsync(target.Account);
                    await CompleteAsync(tag, "GETQUOTAROOT completed", expunge: true);
                    break;
                }
            case ImapVerb.GetQuota:
                {
                    var account = (await AccountsAsync()).FirstOrDefault(x => RootOf(x) == command.Mailbox)
                        ?? throw new MailStoreException(MailStoreFailure.NotFound);
                    await QuotaAsync(account);
                    await CompleteAsync(tag, "GETQUOTA completed", expunge: true);
                    break;
                }
            case ImapVerb.SetQuota:
                await NoAsync(tag, "[NOPERM] Quotas are set by the administrator");
                break;
            default:
                await SelectedCommandAsync(tag, command);
                break;
        }
    }

    private static string RootOf(Account account) => account.Prefix.TrimEnd(Delimiter);

    // STORAGE counts units of 1024 octets (RFC 9208).
    private async Task QuotaAsync(Account account)
    {
        var quota = await Store.GetQuotaAsync(account.Context, cancel);
        response.Raw("* QUOTA ").Mailbox(RootOf(account))
            .Raw($" (STORAGE {(quota.UsedBytes + 1023) / 1024} {quota.QuotaBytes / 1024} MESSAGE {quota.Messages} {quota.QuotaMessages})")
            .End();
        await SendAsync();
    }

    private async Task CreateAsync(string tag, string name)
    {
        // A trailing delimiter only says that children will be created.
        if (name.EndsWith(Delimiter)) name = name[..^1];
        if (await LocateAsync(name) is not { } located)
        {
            await NoAsync(tag, "[CANNOT] A folder cannot be created there");
            return;
        }
        var existing = (await Store.ListFoldersAsync(located.Account.Context, cancel)).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        if (existing.Contains(located.Name)) throw new MailStoreException(MailStoreFailure.Exists);
        // Parents that do not exist are created with it.
        var segments = located.Name.Split(Delimiter);
        for (var depth = 1; depth < segments.Length; depth++)
        {
            var parent = string.Join(Delimiter, segments.Take(depth));
            if (!existing.Contains(parent)) await Store.CreateFolderAsync(located.Account.Context, parent, cancel);
        }
        await Store.CreateFolderAsync(located.Account.Context, located.Name, cancel);
        await CompleteAsync(tag, "CREATE completed", expunge: true);
    }

    private async Task RenameAsync(string tag, string from, string to)
    {
        var source = await RequireAsync(from);
        if (to.EndsWith(Delimiter)) to = to[..^1];
        if (await LocateAsync(to) is not { } located || located.Account.Context != source.Context)
        {
            await NoAsync(tag, "[CANNOT] A folder stays in its mailbox");
            return;
        }
        await Store.RenameFolderAsync(source.Context, source.Folder.Id, located.Name, cancel);
        await CompleteAsync(tag, "RENAME completed", expunge: true);
    }

    private sealed record Listed(string Name, bool Selectable, bool Subscribed, SpecialUse Special);

    private async Task ListAsync(string tag, ImapCommand command)
    {
        var lsub = command.Verb == ImapVerb.Lsub;
        var verb = lsub ? "LSUB" : "LIST";
        if (command.Argument.Length == 0)
        {
            // Asks only for the delimiter.
            await UntaggedAsync(verb + " (\\Noselect) \"/\" \"\"");
            await CompleteAsync(tag, verb + " completed", expunge: true);
            return;
        }
        var all = new List<Listed>();
        var accounts = await AccountsAsync();
        foreach (var account in accounts)
        {
            if (!account.Personal)
            {
                if (all.All(x => x.Name != SharedRoot)) all.Add(new(SharedRoot, false, false, SpecialUse.None));
                all.Add(new(RootOf(account), false, false, SpecialUse.None));
            }
            foreach (var folder in await Store.ListFoldersAsync(account.Context, cancel))
                if (!account.Personal || !Reserved(folder.Name))
                    all.Add(new(account.Prefix + folder.Name, true, folder.Subscribed,
                        account.Personal ? folder.Special : SpecialUse.None));
        }
        var parents = new HashSet<string>(StringComparer.Ordinal);
        var subscribedParents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in all)
            for (var slash = item.Name.LastIndexOf(Delimiter); slash > 0; slash = item.Name.LastIndexOf(Delimiter, slash - 1))
            {
                parents.Add(item.Name[..slash]);
                if (item.Subscribed) subscribedParents.Add(item.Name[..slash]);
            }
        var pattern = command.Mailbox + command.Argument;
        foreach (var item in all)
        {
            var shown = !lsub || item.Subscribed;
            // With "%", a parent stands for the subscribed folders below it (RFC 3501 6.3.9).
            var placeholder = lsub && !item.Subscribed && command.Argument.Contains('%') && subscribedParents.Contains(item.Name);
            if (!shown && !placeholder || !ImapMailboxPattern.Matches(pattern, item.Name)) continue;
            if (command.SpecialUseOnly && item.Special is SpecialUse.None or SpecialUse.Inbox) continue;
            var attributes = new List<string>(3);
            if (!item.Selectable || placeholder) attributes.Add("\\Noselect");
            attributes.Add(parents.Contains(item.Name) ? "\\HasChildren" : "\\HasNoChildren");
            if (item.Special is not (SpecialUse.None or SpecialUse.Inbox)) attributes.Add("\\" + item.Special);
            response.Raw($"* {verb} ({string.Join(' ', attributes)}) \"/\" ").Mailbox(item.Name).End();
            await SendAsync();
        }
        await CompleteAsync(tag, verb + " completed", expunge: true);
    }

    private async Task StatusAsync(string tag, ImapCommand command)
    {
        var target = await RequireAsync(command.Mailbox);
        var snapshot = await Store.OpenFolderAsync(target.Context, target.Folder.Id, claimRecent: false, cancel);
        var values = new List<string>();
        void Add(ImapStatusItems item, string name, long value)
        {
            if (command.Status.HasFlag(item)) values.Add($"{name} {value}");
        }
        Add(ImapStatusItems.Messages, "MESSAGES", snapshot.Messages);
        Add(ImapStatusItems.Recent, "RECENT", snapshot.RecentMessages);
        Add(ImapStatusItems.UidNext, "UIDNEXT", snapshot.UidNext);
        Add(ImapStatusItems.UidValidity, "UIDVALIDITY", snapshot.UidValidity);
        Add(ImapStatusItems.Unseen, "UNSEEN", snapshot.Unseen);
        Add(ImapStatusItems.Deleted, "DELETED", snapshot.Deleted);
        Add(ImapStatusItems.DeletedStorage, "DELETED-STORAGE", snapshot.DeletedBytes);
        if (command.Status.HasFlag(ImapStatusItems.AppendLimit))
            Add(ImapStatusItems.AppendLimit, "APPENDLIMIT", await AppendLimitAsync(target.Context));
        response.Raw("* STATUS ").Mailbox(command.Mailbox).Raw($" ({string.Join(' ', values)})").End();
        await SendAsync();
        await CompleteAsync(tag, "STATUS completed", expunge: true);
    }

    private async Task<long> AppendLimitAsync(MailAccessContext context) =>
        Math.Min(Options.MaximumAppendBytes, await Store.GetAppendLimitAsync(context, cancel));
}
