using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The mailbox store (008) on the PostgresMailAccess role. Every transaction is scoped to one organization
/// and one mailbox by row security and checks the principal's rights again; writers lock the mailbox row, so UIDs,
/// MODSEQs and quota counters cannot race.</summary>
public sealed class PostgresMailboxStore(NpgsqlDataSource source, IContentStore content, IContentScanner scanner)
    : IMailboxStore, IMailboxChangeFeed, IAsyncDisposable
{
    public PostgresMailboxStore(string connectionString, IContentStore content, IContentScanner scanner)
        : this(NpgsqlDataSource.Create(connectionString), content, scanner) { }

    private const int MaximumFolders = 500, MaximumEntries = 10_000, MaximumStructures = 100;
    private const string EntryColumns =
        "e.uid,e.modseq,e.size,e.internal_date,e.flags,e.keywords,e.sent_date,e.message_id,e.subject,e.sender,e.recipients";
    private volatile bool validated;

    public async Task ValidateAsync(CancellationToken ct)
    {
        validated = false;
        await PostgresMailRoleGuard.ValidateAccessAsync(source, ct);
        validated = true;
    }

    public async Task<IReadOnlyList<AccessibleMailbox>> ListAsync(Guid tenantId, Guid principalId, CancellationToken ct)
    {
        await using var scope = await Scope.OpenAsync(Source(), tenantId, null, ct);
        await using var command = scope.Command("""
            SELECT m.id, m.display_name, CASE WHEN m.owner_principal_id = p.id THEN 7 ELSE g.rights END, a.address
            FROM mail_principals p
            JOIN mail_mailboxes m ON m.tenant_id = p.tenant_id AND m.enabled AND m.deleted_at IS NULL
            LEFT JOIN mail_addresses a ON a.tenant_id = m.tenant_id AND a.mailbox_id = m.id
            LEFT JOIN mail_grants g ON g.tenant_id = m.tenant_id AND g.mailbox_id = m.id AND g.principal_id = p.id
            WHERE p.tenant_id = @tenant AND p.id = @principal AND p.enabled
                AND (m.owner_principal_id = p.id OR g.rights IS NOT NULL)
            ORDER BY m.display_name, m.id
            """);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("principal", principalId);
        var result = new List<AccessibleMailbox>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), (MailRights)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return result;
    }

    public async Task<IReadOnlyList<MailFolder>> ListFoldersAsync(MailAccessContext context, CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct);
        return await FoldersAsync(scope, ct);
    }

    public async Task<MailFolder> CreateFolderAsync(MailAccessContext context, string name, CancellationToken ct)
    {
        var normalized = FolderName.Normalize(name) ?? throw Refused(MailStoreFailure.Invalid);
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        var folders = await FoldersAsync(scope, ct);
        if (folders.Any(x => x.Name == normalized)) throw Refused(MailStoreFailure.Exists);
        if (folders.Count >= MaximumFolders) throw Refused(MailStoreFailure.LimitReached);
        await using var insert = scope.Command("""
            INSERT INTO mail_folders(tenant_id, mailbox_id, name, uid_validity, subscribed)
            VALUES (@tenant, @mailbox, @name, nextval('mail_uid_validity'), true) RETURNING id
            """);
        insert.Parameters.AddWithValue("tenant", context.TenantId);
        insert.Parameters.AddWithValue("mailbox", context.MailboxId);
        insert.Parameters.AddWithValue("name", normalized);
        var id = (Guid)(await insert.ExecuteScalarAsync(ct))!;
        await scope.CommitAsync(ct);
        return new(id, normalized, SpecialUse.None, true);
    }

    public async Task RenameFolderAsync(MailAccessContext context, Guid folderId, string name, CancellationToken ct)
    {
        var target = FolderName.Normalize(name) ?? throw Refused(MailStoreFailure.Invalid);
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        var folders = await FoldersAsync(scope, ct);
        var folder = folders.FirstOrDefault(x => x.Id == folderId) ?? throw Refused(MailStoreFailure.NotFound);
        if (folder.Special != SpecialUse.None || target.StartsWith(folder.Name + "/", StringComparison.Ordinal))
            throw Refused(MailStoreFailure.Invalid);
        var moved = folders.Where(x => x.Id == folderId || x.Name.StartsWith(folder.Name + "/", StringComparison.Ordinal))
            .Select(x => (x.Id, Name: target + x.Name[folder.Name.Length..])).ToArray();
        if (moved.Any(x => FolderName.Normalize(x.Name) != x.Name)) throw Refused(MailStoreFailure.Invalid);
        var kept = folders.Where(x => moved.All(m => m.Id != x.Id)).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        if (moved.Any(x => kept.Contains(x.Name))) throw Refused(MailStoreFailure.Exists);
        // Deepest first: a folder moved below its old parent's name never meets one not yet renamed.
        foreach (var (id, renamed) in moved.OrderByDescending(x => x.Name.Length))
        {
            await using var update = scope.Command("UPDATE mail_folders SET name=@name WHERE id=@id");
            update.Parameters.AddWithValue("name", renamed);
            update.Parameters.AddWithValue("id", id);
            await update.ExecuteNonQueryAsync(ct);
        }
        await scope.CommitAsync(ct);
    }

    public async Task DeleteFolderAsync(MailAccessContext context, Guid folderId, CancellationToken ct)
    {
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        var folders = await FoldersAsync(scope, ct);
        var folder = folders.FirstOrDefault(x => x.Id == folderId) ?? throw Refused(MailStoreFailure.NotFound);
        if (folder.Special != SpecialUse.None || folders.Any(x => x.Name.StartsWith(folder.Name + "/", StringComparison.Ordinal)))
            throw Refused(MailStoreFailure.Invalid);
        await using (var all = scope.Command("SELECT COALESCE(array_agg(uid), '{}') FROM mail_entries WHERE folder_id=@folder"))
        {
            all.Parameters.AddWithValue("folder", folderId);
            await ExpungeAsync(scope, context, folderId, (long[])(await all.ExecuteScalarAsync(ct))!, ct);
        }
        await using var delete = scope.Command("DELETE FROM mail_folders WHERE id=@folder");
        delete.Parameters.AddWithValue("folder", folderId);
        await delete.ExecuteNonQueryAsync(ct);
        await scope.CommitAsync(ct);
    }

    public async Task SubscribeAsync(MailAccessContext context, Guid folderId, bool subscribed, CancellationToken ct)
    {
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        await using var update = scope.Command("UPDATE mail_folders SET subscribed=@subscribed WHERE id=@folder");
        update.Parameters.AddWithValue("subscribed", subscribed);
        update.Parameters.AddWithValue("folder", folderId);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw Refused(MailStoreFailure.NotFound);
        await scope.CommitAsync(ct);
    }

    public async Task<FolderSnapshot> OpenFolderAsync(MailAccessContext context, Guid folderId, bool claimRecent, CancellationToken ct)
    {
        await using var scope = claimRecent
            ? await LockAsync(context, MailRights.Write, ct)
            : await OpenAsync(context, MailRights.Read, ct, System.Data.IsolationLevel.RepeatableRead);
        await using var command = scope.Command("""
            SELECT f.uid_validity, f.uid_next, m.modseq,
                (SELECT count(*) FROM mail_entries e WHERE e.folder_id = f.id),
                (SELECT count(*) FROM mail_entries e WHERE e.folder_id = f.id AND e.flags & 1 = 0),
                (SELECT count(*) FROM mail_entries e WHERE e.folder_id = f.id AND e.recent),
                (SELECT count(*) FROM mail_entries e WHERE e.folder_id = f.id AND e.flags & 8 = 8),
                (SELECT COALESCE(sum(e.size), 0)::bigint FROM mail_entries e WHERE e.folder_id = f.id AND e.flags & 8 = 8)
            FROM mail_folders f JOIN mail_mailboxes m ON m.tenant_id = f.tenant_id AND m.id = f.mailbox_id
            WHERE f.id = @folder
            """);
        command.Parameters.AddWithValue("folder", folderId);
        FolderSnapshot snapshot;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw Refused(MailStoreFailure.NotFound);
            snapshot = new(folderId, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), [])
            { RecentMessages = reader.GetInt64(5), Deleted = reader.GetInt64(6), DeletedBytes = reader.GetInt64(7) };
        }
        if (!claimRecent) return snapshot;
        var recent = new List<long>();
        await using (var claim = scope.Command(
            "UPDATE mail_entries SET recent=false WHERE folder_id=@folder AND recent RETURNING uid"))
        {
            claim.Parameters.AddWithValue("folder", folderId);
            await using var reader = await claim.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) recent.Add(reader.GetInt64(0));
        }
        await scope.CommitAsync(ct);
        recent.Sort();
        return snapshot with { Recent = recent };
    }

    public async Task<IReadOnlyList<MailEntry>> ListEntriesAsync(MailAccessContext context, Guid folderId, UidSet? uids,
        long changedSince, int limit, CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct, System.Data.IsolationLevel.RepeatableRead);
        var (low, high) = await RangesAsync(scope, folderId, uids, ct);
        await using var command = scope.Command($"""
            SELECT {EntryColumns} FROM mail_entries e
            WHERE e.folder_id = @folder AND e.modseq > @since
                AND EXISTS (SELECT 1 FROM unnest(@low, @high) r(low, high) WHERE e.uid BETWEEN r.low AND r.high)
            ORDER BY e.uid LIMIT @limit
            """);
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("since", changedSince);
        command.Parameters.AddWithValue("low", low);
        command.Parameters.AddWithValue("high", high);
        command.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, MaximumEntries));
        return await EntriesAsync(command, ct);
    }

    public async Task<IReadOnlyList<MessageState>> ListStatesAsync(MailAccessContext context, Guid folderId, long afterUid,
        CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct, System.Data.IsolationLevel.RepeatableRead);
        await RequireFolderAsync(scope, folderId, ct);
        await using var command = scope.Command($"""
            SELECT uid, modseq, flags, keywords FROM mail_entries
            WHERE folder_id = @folder AND uid > @after ORDER BY uid LIMIT {MaximumEntries}
            """);
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("after", afterUid);
        var result = new List<MessageState>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var keywords = reader.GetFieldValue<string[]>(3);
            result.Add(new(reader.GetInt64(0), reader.GetInt64(1), (MessageFlags)reader.GetInt16(2),
                keywords.Length == 0 ? [] : keywords));
        }
        return result;
    }

    public async Task<MailStructure> GetStructureAsync(MailAccessContext context, Guid folderId, long uid, CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct);
        await using var command = scope.Command(
            "SELECT header_block, structure::text FROM mail_entries WHERE folder_id=@folder AND uid=@uid");
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("uid", uid);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw Refused(MailStoreFailure.NotFound);
        return new(reader.IsDBNull(0) ? [] : reader.GetFieldValue<byte[]>(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    public async Task<IReadOnlyDictionary<long, MailStructure>> GetStructuresAsync(MailAccessContext context, Guid folderId,
        IReadOnlyList<long> uids, CancellationToken ct)
    {
        // Each header can be 64 KiB: a caller takes them a few at a time.
        if (uids.Count > MaximumStructures) throw Refused(MailStoreFailure.Invalid);
        await using var scope = await OpenAsync(context, MailRights.Read, ct, System.Data.IsolationLevel.RepeatableRead);
        await RequireFolderAsync(scope, folderId, ct);
        await using var command = scope.Command(
            "SELECT uid, header_block, structure::text FROM mail_entries WHERE folder_id=@folder AND uid = ANY(@uids)");
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("uids", uids.ToArray());
        var result = new Dictionary<long, MailStructure>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetInt64(0)] = new(reader.IsDBNull(1) ? [] : reader.GetFieldValue<byte[]>(1),
                reader.IsDBNull(2) ? null : reader.GetString(2));
        return result;
    }

    public async Task<long> GetAppendLimitAsync(MailAccessContext context, CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct);
        await using var command = scope.Command("""
            SELECT COALESCE(max(max_message_bytes), 26214400)::bigint FROM mail_settings WHERE tenant_id = @tenant
            """);
        command.Parameters.AddWithValue("tenant", context.TenantId);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<Stream> OpenContentAsync(MailAccessContext context, Guid folderId, long uid, long offset, CancellationToken ct)
    {
        ContentReference reference;
        await using (var scope = await OpenAsync(context, MailRights.Read, ct))
        {
            await using var command = scope.Command("""
                SELECT c.id, c.length, c.sha256, c.envelope FROM mail_entries e
                JOIN mail_content c ON c.tenant_id = e.tenant_id AND c.id = e.content_id
                WHERE e.folder_id=@folder AND e.uid=@uid
                """);
            command.Parameters.AddWithValue("folder", folderId);
            command.Parameters.AddWithValue("uid", uid);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw Refused(MailStoreFailure.NotFound);
            reference = new(new(context.TenantId, reader.GetGuid(0)), reader.GetInt64(1), reader.GetString(2),
                reader.GetFieldValue<byte[]>(3));
        }
        try { return await content.OpenReadAsync(reference, offset, ct); }
        catch (Exception ex) when (ex is ContentUnavailableException or ContentIntegrityException)
        { throw Refused(MailStoreFailure.ContentUnavailable); }
    }

    public async Task<AppendedMessage> AppendAsync(MailAccessContext context, Guid folderId, MailAppend message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.Content.CanSeek) throw new ArgumentException("The message is buffered before it is appended.");
        var keywords = Keywords.Normalize(message.Keywords) ?? throw Refused(MailStoreFailure.Invalid);
        if ((message.Flags & ~MessageFlags.All) != 0 || message.Content.Length == 0) throw Refused(MailStoreFailure.Invalid);
        var length = message.Content.Length;
        bool scan;
        await using (var scope = await OpenAsync(context, MailRights.Write, ct))
        {
            await using var policy = scope.Command("""
                SELECT COALESCE(s.malware_scan, 1) = 1, COALESCE(s.max_message_bytes, 26214400)
                FROM (VALUES (1)) one LEFT JOIN mail_settings s ON s.tenant_id = @tenant
                """);
            policy.Parameters.AddWithValue("tenant", context.TenantId);
            await using var reader = await policy.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            scan = reader.GetBoolean(0);
            if (length > reader.GetInt32(1)) throw Refused(MailStoreFailure.TooLarge);
        }
        if (scan)
        {
            message.Content.Position = 0;
            var outcome = await scanner.ScanAsync(message.Content, ct);
            if (outcome != ContentScanOutcome.Clean)
                throw Refused(outcome == ContentScanOutcome.Infected ? MailStoreFailure.Infected : MailStoreFailure.ScanUnavailable);
        }
        var metadata = await MailMetadata.ReadAsync(message.Content, ct);
        var contentId = Guid.NewGuid();
        // The record comes before the object, so an abandoned upload is found and removed (008-FR-018).
        await using (var scope = await LockAsync(context, MailRights.Write, ct))
        {
            await RequireFolderAsync(scope, folderId, ct);
            if (!scope.Fits(length, 1)) throw Refused(MailStoreFailure.OverQuota);
            await using var reserve = scope.Command("INSERT INTO mail_content(tenant_id, id) VALUES (@tenant, @id)");
            reserve.Parameters.AddWithValue("tenant", context.TenantId);
            reserve.Parameters.AddWithValue("id", contentId);
            await reserve.ExecuteNonQueryAsync(ct);
            await scope.CommitAsync(ct);
        }
        ContentReference reference;
        message.Content.Position = 0;
        try { reference = await content.PutAsync(new(context.TenantId, contentId), message.Content, length, ct); }
        catch (ContentUnavailableException) { throw Refused(MailStoreFailure.ContentUnavailable); }

        await using var write = await LockAsync(context, MailRights.Write, ct);
        await RequireFolderAsync(write, folderId, ct);
        if (!write.Fits(length, 1)) throw Refused(MailStoreFailure.OverQuota);
        await using (var stored = write.Command("""
            UPDATE mail_content SET stored=true, length=@length, sha256=@sha, envelope=@envelope
            WHERE tenant_id=@tenant AND id=@id
            """))
        {
            stored.Parameters.AddWithValue("tenant", context.TenantId);
            stored.Parameters.AddWithValue("id", contentId);
            stored.Parameters.AddWithValue("length", reference.Length);
            stored.Parameters.AddWithValue("sha", reference.Sha256);
            stored.Parameters.AddWithValue("envelope", reference.Envelope);
            if (await stored.ExecuteNonQueryAsync(ct) != 1) throw Refused(MailStoreFailure.ContentUnavailable);
        }
        await using var add = write.Command("""
            SELECT u.uid, f.uid_validity, m.modseq FROM
                (SELECT rystem_mail_add(@tenant, @mailbox, @folder, @content, @size, @flags, @keywords, @date, @meta) AS uid) u,
                mail_folders f, mail_mailboxes m
            WHERE f.id = @folder AND m.id = @mailbox
            """);
        add.Parameters.AddWithValue("tenant", context.TenantId);
        add.Parameters.AddWithValue("mailbox", context.MailboxId);
        add.Parameters.AddWithValue("folder", folderId);
        add.Parameters.AddWithValue("content", contentId);
        add.Parameters.AddWithValue("size", length);
        add.Parameters.AddWithValue("flags", (int)message.Flags);
        add.Parameters.AddWithValue("keywords", keywords);
        add.Parameters.AddWithValue("date", message.InternalDate.ToUniversalTime());
        add.Parameters.AddWithValue("meta", NpgsqlDbType.Jsonb, metadata.ToJson());
        long uid;
        await using (var reader = await add.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            uid = reader.GetInt64(0);
        }
        // Read after the add: the row values of the same statement are those from before it.
        var (validity, modSeq) = await IdentifiersAsync(write, folderId, context.MailboxId, ct);
        await write.CommitAsync(ct);
        return new(validity, uid, modSeq);
    }

    public async Task<FlagsResult> SetFlagsAsync(MailAccessContext context, Guid folderId, UidSet uids, FlagChange change,
        MessageFlags flags, IReadOnlyList<string> keywords, long? unchangedSince, CancellationToken ct)
    {
        var given = Keywords.Normalize(keywords) ?? throw Refused(MailStoreFailure.Invalid);
        if ((flags & ~MessageFlags.All) != 0) throw Refused(MailStoreFailure.Invalid);
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        await RequireFolderAsync(scope, folderId, ct);
        var (low, high) = await RangesAsync(scope, folderId, uids, ct);
        var changed = new List<(long Uid, int Flags, string Keywords)>();
        var modified = new List<long>();
        await using (var select = scope.Command($"""
            SELECT e.uid, e.modseq, e.flags, e.keywords FROM mail_entries e WHERE e.folder_id = @folder
                AND EXISTS (SELECT 1 FROM unnest(@low, @high) r(low, high) WHERE e.uid BETWEEN r.low AND r.high)
            ORDER BY e.uid
            """))
        {
            select.Parameters.AddWithValue("folder", folderId);
            select.Parameters.AddWithValue("low", low);
            select.Parameters.AddWithValue("high", high);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var uid = reader.GetInt64(0);
                if (unchangedSince is { } since && reader.GetInt64(1) > since) { modified.Add(uid); continue; }
                var oldFlags = (MessageFlags)reader.GetInt16(2);
                var oldWords = reader.GetFieldValue<string[]>(3);
                var newFlags = change switch
                {
                    FlagChange.Add => oldFlags | flags,
                    FlagChange.Remove => oldFlags & ~flags,
                    _ => flags
                };
                var newWords = change switch
                {
                    FlagChange.Add => oldWords.Union(given, StringComparer.OrdinalIgnoreCase).ToArray(),
                    FlagChange.Remove => oldWords.Except(given, StringComparer.OrdinalIgnoreCase).ToArray(),
                    _ => given
                };
                if (newWords.Length > Keywords.Maximum) throw Refused(MailStoreFailure.LimitReached);
                if (newFlags != oldFlags || !newWords.ToHashSet(StringComparer.Ordinal).SetEquals(oldWords))
                    changed.Add((uid, (int)newFlags, string.Join(' ', newWords)));
            }
        }
        if (changed.Count == 0) return new([], modified);
        var modSeq = await NextModSeqAsync(scope, context, ct);
        await using (var update = scope.Command("""
            UPDATE mail_entries e SET flags = c.flags, keywords = string_to_array(c.keywords, ' '), modseq = @modseq
            FROM unnest(@uids, @flags, @words) c(uid, flags, keywords)
            WHERE e.folder_id = @folder AND e.uid = c.uid
            """))
        {
            update.Parameters.AddWithValue("folder", folderId);
            update.Parameters.AddWithValue("modseq", modSeq);
            update.Parameters.AddWithValue("uids", changed.Select(x => x.Uid).ToArray());
            update.Parameters.AddWithValue("flags", changed.Select(x => (short)x.Flags).ToArray());
            update.Parameters.AddWithValue("words", changed.Select(x => x.Keywords).ToArray());
            await update.ExecuteNonQueryAsync(ct);
        }
        await using var read = scope.Command(
            $"SELECT {EntryColumns} FROM mail_entries e WHERE e.folder_id=@folder AND e.uid = ANY(@uids) ORDER BY e.uid");
        read.Parameters.AddWithValue("folder", folderId);
        read.Parameters.AddWithValue("uids", changed.Select(x => x.Uid).ToArray());
        var updated = await EntriesAsync(read, ct);
        await scope.CommitAsync(ct);
        return new(updated, modified);
    }

    public Task<UidMapping> CopyAsync(MailAccessContext context, Guid folderId, UidSet uids, Guid targetFolderId, CancellationToken ct) =>
        TransferAsync(context, folderId, uids, targetFolderId, move: false, ct);

    public Task<UidMapping> MoveAsync(MailAccessContext context, Guid folderId, UidSet uids, Guid targetFolderId, CancellationToken ct) =>
        TransferAsync(context, folderId, uids, targetFolderId, move: true, ct);

    private async Task<UidMapping> TransferAsync(MailAccessContext context, Guid folderId, UidSet uids, Guid targetFolderId,
        bool move, CancellationToken ct)
    {
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        await RequireFolderAsync(scope, folderId, ct);
        await RequireFolderAsync(scope, targetFolderId, ct);
        if (move && folderId == targetFolderId) throw Refused(MailStoreFailure.Invalid);
        var entries = await SelectAsync(scope, folderId, uids, "", ct);
        // Moving adds nothing to the mailbox; copying does.
        if (!move && !scope.Fits(entries.Sum(x => x.Size), entries.Count)) throw Refused(MailStoreFailure.OverQuota);
        var mapping = new List<(long, long)>(entries.Count);
        foreach (var (uid, _) in entries)
        {
            await using var copy = scope.Command("""
                SELECT rystem_mail_add(@tenant, @mailbox, @target, e.content_id, e.size, e.flags, e.keywords, e.internal_date,
                    jsonb_build_object('sentAt', e.sent_date, 'messageId', e.message_id, 'subject', e.subject,
                        'sender', e.sender, 'recipients', e.recipients, 'headers', encode(e.header_block, 'base64'),
                        'structure', e.structure, 'body', s.body))
                FROM mail_entries e LEFT JOIN mail_search_text s ON s.folder_id = e.folder_id AND s.uid = e.uid
                WHERE e.folder_id = @folder AND e.uid = @uid
                """);
            copy.Parameters.AddWithValue("tenant", context.TenantId);
            copy.Parameters.AddWithValue("mailbox", context.MailboxId);
            copy.Parameters.AddWithValue("target", targetFolderId);
            copy.Parameters.AddWithValue("folder", folderId);
            copy.Parameters.AddWithValue("uid", uid);
            mapping.Add((uid, (long)(await copy.ExecuteScalarAsync(ct))!));
        }
        if (move) await ExpungeAsync(scope, context, folderId, entries.Select(x => x.Uid).ToArray(), ct);
        var (validity, _) = await IdentifiersAsync(scope, targetFolderId, context.MailboxId, ct);
        await scope.CommitAsync(ct);
        return new(validity, mapping);
    }

    public async Task<IReadOnlyList<long>> ExpungeAsync(MailAccessContext context, Guid folderId, UidSet? uids, CancellationToken ct)
    {
        await using var scope = await LockAsync(context, MailRights.Write, ct);
        await RequireFolderAsync(scope, folderId, ct);
        var entries = (await SelectAsync(scope, folderId, uids, "AND e.flags & 8 <> 0", ct)).Select(x => x.Uid).ToArray();
        await ExpungeAsync(scope, context, folderId, entries, ct);
        await scope.CommitAsync(ct);
        return entries;
    }

    public async Task<IReadOnlyList<long>> SearchAsync(MailAccessContext context, Guid folderId, MailQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var scope = await OpenAsync(context, MailRights.Read, ct, System.Data.IsolationLevel.RepeatableRead);
        await RequireFolderAsync(scope, folderId, ct);
        var conditions = new List<string> { "e.folder_id = @folder" };
        await using var command = scope.Command("");
        command.Parameters.AddWithValue("folder", folderId);
        void Where(string condition, string name, object value)
        {
            conditions.Add(condition);
            command.Parameters.AddWithValue(name, value);
        }
        static string Like(string text) => "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        if (new[] { query.Text, query.Subject, query.From, query.To, query.Keyword, query.Body }.Any(x => x is { Length: > 1000 } || x?.Contains('\0') == true))
            throw Refused(MailStoreFailure.Invalid);
        if (query.Text is { } text)
            Where("(e.subject ILIKE @text OR e.sender ILIKE @text OR e.recipients ILIKE @text OR s.body ILIKE @text)", "text", Like(text));
        if (query.Body is { } body) Where("s.body ILIKE @body", "body", Like(body));
        if (query.AfterUid is { } after) Where("e.uid > @after", "after", after);
        if (query.Subject is { } subject) Where("e.subject ILIKE @subject", "subject", Like(subject));
        if (query.From is { } from) Where("e.sender ILIKE @from", "from", Like(from));
        if (query.To is { } to) Where("e.recipients ILIKE @to", "to", Like(to));
        if (query.Since is { } since) Where("e.internal_date >= @since", "since", since.ToUniversalTime());
        if (query.Before is { } before) Where("e.internal_date < @before", "before", before.ToUniversalTime());
        if (query.LargerThan is { } larger) Where("e.size > @larger", "larger", larger);
        if (query.SmallerThan is { } smaller) Where("e.size < @smaller", "smaller", smaller);
        if (query.WithFlags != 0) Where("e.flags & @with = @with", "with", (int)query.WithFlags);
        if (query.WithoutFlags != 0) Where("e.flags & @without = 0", "without", (int)query.WithoutFlags);
        if (query.Keyword is { } keyword)
            Where("EXISTS (SELECT 1 FROM unnest(e.keywords) k WHERE lower(k) = lower(@keyword))", "keyword", keyword);
        command.CommandText = $"""
            SELECT e.uid FROM mail_entries e
            LEFT JOIN mail_search_text s ON s.folder_id = e.folder_id AND s.uid = e.uid
            WHERE {string.Join(" AND ", conditions)} ORDER BY e.uid LIMIT {MaximumEntries}
            """;
        var result = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetInt64(0));
        return result;
    }

    public async Task<FolderChanges> ChangesSinceAsync(MailAccessContext context, Guid folderId, long modSeq, CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct, System.Data.IsolationLevel.RepeatableRead);
        await RequireFolderAsync(scope, folderId, ct);
        var (_, highest) = await IdentifiersAsync(scope, folderId, context.MailboxId, ct);
        await using var changed = scope.Command($"""
            SELECT {EntryColumns} FROM mail_entries e WHERE e.folder_id=@folder AND e.modseq > @since
            ORDER BY e.uid LIMIT {MaximumEntries}
            """);
        changed.Parameters.AddWithValue("folder", folderId);
        changed.Parameters.AddWithValue("since", modSeq);
        var entries = await EntriesAsync(changed, ct);
        var vanished = new List<long>();
        await using var gone = scope.Command(
            "SELECT uid FROM mail_tombstones WHERE folder_id=@folder AND modseq > @since ORDER BY uid");
        gone.Parameters.AddWithValue("folder", folderId);
        gone.Parameters.AddWithValue("since", modSeq);
        await using var reader = await gone.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) vanished.Add(reader.GetInt64(0));
        return new(highest, entries, vanished);
    }

    public async Task<MailboxQuota> GetQuotaAsync(MailAccessContext context, CancellationToken ct)
    {
        await using var scope = await OpenAsync(context, MailRights.Read, ct);
        await using var command = scope.Command(
            "SELECT used_bytes, quota_bytes, message_count, quota_messages FROM mail_mailboxes WHERE id=@mailbox");
        command.Parameters.AddWithValue("mailbox", context.MailboxId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    public async Task<long> WaitForChangeAsync(MailAccessContext context, long knownModSeq, TimeSpan timeout, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using var listener = await Source().OpenConnectionAsync(ct);
        var woken = false;
        listener.Notification += (_, e) =>
        {
            if (e.Payload.StartsWith(context.MailboxId.ToString("D") + ":", StringComparison.Ordinal)) woken = true;
        };
        await using (var listen = new NpgsqlCommand("LISTEN rystem_mail", listener))
            await listen.ExecuteNonQueryAsync(ct);
        while (true)
        {
            long current;
            await using (var scope = await OpenAsync(context, MailRights.Read, ct))
            {
                await using var command = scope.Command("SELECT modseq FROM mail_mailboxes WHERE id=@mailbox");
                command.Parameters.AddWithValue("mailbox", context.MailboxId);
                current = (long)(await command.ExecuteScalarAsync(ct))!;
            }
            var left = timeout - started.Elapsed;
            if (current > knownModSeq || left <= TimeSpan.Zero) return current;
            // Look again now and then, in case a notification was lost.
            var pause = left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5);
            var looked = System.Diagnostics.Stopwatch.StartNew();
            woken = false;
            while (!woken && looked.Elapsed < pause)
                if (!await listener.WaitAsync(pause - looked.Elapsed + TimeSpan.FromMilliseconds(1), ct)) break;
        }
    }

    private NpgsqlDataSource Source() => validated
        ? source : throw new InvalidOperationException("The mail access database role has not been validated.");

    private static MailStoreException Refused(MailStoreFailure failure) => new(failure);

    private async Task<Scope> OpenAsync(MailAccessContext context, MailRights needed, CancellationToken ct,
        System.Data.IsolationLevel isolation = System.Data.IsolationLevel.ReadCommitted)
    {
        var scope = await Scope.OpenAsync(Source(), context.TenantId, context.MailboxId, ct, isolation);
        try
        {
            await AuthorizeAsync(scope, context, needed, ct);
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private async Task<Scope> LockAsync(MailAccessContext context, MailRights needed, CancellationToken ct)
    {
        var scope = await Scope.OpenAsync(Source(), context.TenantId, context.MailboxId, ct);
        try
        {
            await using (var command = scope.Command("SELECT * FROM rystem_mail_lock(@tenant, @mailbox)"))
            {
                command.Parameters.AddWithValue("tenant", context.TenantId);
                command.Parameters.AddWithValue("mailbox", context.MailboxId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw Refused(MailStoreFailure.Denied);
                scope.Usage = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
            }
            await AuthorizeAsync(scope, context, needed, ct);
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private static async Task AuthorizeAsync(Scope scope, MailAccessContext context, MailRights needed, CancellationToken ct)
    {
        await using var command = scope.Command("""
            SELECT CASE WHEN m.owner_principal_id = p.id THEN 7 ELSE g.rights END
            FROM mail_mailboxes m JOIN mail_principals p ON p.tenant_id = m.tenant_id AND p.id = @principal AND p.enabled
            LEFT JOIN mail_grants g ON g.tenant_id = m.tenant_id AND g.mailbox_id = m.id AND g.principal_id = p.id
            WHERE m.tenant_id = @tenant AND m.id = @mailbox AND m.enabled AND m.deleted_at IS NULL
            """);
        command.Parameters.AddWithValue("tenant", context.TenantId);
        command.Parameters.AddWithValue("mailbox", context.MailboxId);
        command.Parameters.AddWithValue("principal", context.PrincipalId);
        if (await command.ExecuteScalarAsync(ct) is not int rights || ((MailRights)rights & needed) != needed)
            throw Refused(MailStoreFailure.Denied);
    }

    private static async Task<IReadOnlyList<MailFolder>> FoldersAsync(Scope scope, CancellationToken ct)
    {
        await using var command = scope.Command("SELECT id, name, special, subscribed FROM mail_folders ORDER BY name COLLATE \"C\"");
        var result = new List<MailFolder>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), (SpecialUse)reader.GetInt16(2), reader.GetBoolean(3)));
        return result;
    }

    private static async Task RequireFolderAsync(Scope scope, Guid folderId, CancellationToken ct)
    {
        await using var command = scope.Command("SELECT 1 FROM mail_folders WHERE id=@folder");
        command.Parameters.AddWithValue("folder", folderId);
        if (await command.ExecuteScalarAsync(ct) is null) throw Refused(MailStoreFailure.NotFound);
    }

    private static async Task<(long[] Low, long[] High)> RangesAsync(Scope scope, Guid folderId, UidSet? uids, CancellationToken ct)
    {
        await RequireFolderAsync(scope, folderId, ct);
        if (uids is null) return ([1], [uint.MaxValue]);
        await using var command = scope.Command("SELECT COALESCE(max(uid), 0) FROM mail_entries WHERE folder_id=@folder");
        command.Parameters.AddWithValue("folder", folderId);
        var ranges = uids.Ranges((long)(await command.ExecuteScalarAsync(ct))!).ToArray();
        return (ranges.Select(x => x.Low).ToArray(), ranges.Select(x => x.High).ToArray());
    }

    private static async Task<IReadOnlyList<(long Uid, long Size)>> SelectAsync(Scope scope, Guid folderId, UidSet? uids,
        string condition, CancellationToken ct)
    {
        var (low, high) = await RangesAsync(scope, folderId, uids, ct);
        await using var command = scope.Command($"""
            SELECT e.uid, e.size FROM mail_entries e WHERE e.folder_id = @folder {condition}
                AND EXISTS (SELECT 1 FROM unnest(@low, @high) r(low, high) WHERE e.uid BETWEEN r.low AND r.high)
            ORDER BY e.uid LIMIT {MaximumEntries}
            """);
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("low", low);
        command.Parameters.AddWithValue("high", high);
        var result = new List<(long, long)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return result;
    }

    private static async Task<IReadOnlyList<MailEntry>> EntriesAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var result = new List<MailEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                reader.GetFieldValue<DateTimeOffset>(3), (MessageFlags)reader.GetInt16(4), reader.GetFieldValue<string[]>(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6), Text(7), Text(8), Text(9), Text(10)));
        return result;
    }

    private static async Task ExpungeAsync(Scope scope, MailAccessContext context, Guid folderId, long[] uids, CancellationToken ct)
    {
        if (uids.Length == 0) return;
        await using var command = scope.Command("SELECT rystem_mail_expunge(@tenant, @mailbox, @folder, @uids)");
        command.Parameters.AddWithValue("tenant", context.TenantId);
        command.Parameters.AddWithValue("mailbox", context.MailboxId);
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("uids", uids);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<(long UidValidity, long ModSeq)> IdentifiersAsync(Scope scope, Guid folderId, Guid mailboxId,
        CancellationToken ct)
    {
        await using var command = scope.Command("""
            SELECT f.uid_validity, m.modseq FROM mail_folders f, mail_mailboxes m WHERE f.id=@folder AND m.id=@mailbox
            """);
        command.Parameters.AddWithValue("folder", folderId);
        command.Parameters.AddWithValue("mailbox", mailboxId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw Refused(MailStoreFailure.NotFound);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<long> NextModSeqAsync(Scope scope, MailAccessContext context, CancellationToken ct)
    {
        await using var command = scope.Command("""
            UPDATE mail_mailboxes SET modseq = modseq + 1 WHERE id = @mailbox RETURNING modseq
            """);
        command.Parameters.AddWithValue("mailbox", context.MailboxId);
        var next = (long)(await command.ExecuteScalarAsync(ct))!;
        await using var notify = scope.Command("SELECT pg_notify('rystem_mail', @payload)");
        notify.Parameters.AddWithValue("payload", context.MailboxId.ToString("D") + ":" + next);
        await notify.ExecuteNonQueryAsync(ct);
        return next;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();

    private sealed class Scope(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public (long UsedBytes, long Messages, long QuotaBytes, long QuotaMessages) Usage { get; set; }

        public bool Fits(long bytes, long messages) =>
            Quota.Fits(Usage.UsedBytes, Usage.Messages, bytes, messages, Usage.QuotaBytes, Usage.QuotaMessages);

        public static async Task<Scope> OpenAsync(NpgsqlDataSource source, Guid tenantId, Guid? mailboxId, CancellationToken ct,
            System.Data.IsolationLevel isolation = System.Data.IsolationLevel.ReadCommitted)
        {
            if (tenantId == Guid.Empty || mailboxId == Guid.Empty) throw Refused(MailStoreFailure.Denied);
            var connection = await source.OpenConnectionAsync(ct);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolation, ct);
                await using var command = new NpgsqlCommand(
                    "SELECT set_config('rystem.tenant_id', @tenant, true), set_config('rystem.mailbox_ids', @mailboxes, true)",
                    connection, transaction);
                command.Parameters.AddWithValue("tenant", tenantId.ToString("D"));
                command.Parameters.AddWithValue("mailboxes", mailboxId?.ToString("D") ?? "");
                await command.ExecuteNonQueryAsync(ct);
                return new(connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public NpgsqlCommand Command(string sql) => new(sql, connection, transaction);

        public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

        public async ValueTask DisposeAsync()
        {
            try { await transaction.DisposeAsync(); }
            finally { await connection.DisposeAsync(); }
        }
    }
}
