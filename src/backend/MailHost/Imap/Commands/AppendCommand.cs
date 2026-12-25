using System.Buffers;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.MailHost.Smtp;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>APPEND. What can be refused is refused before the message is asked for; a message already on its way is
/// read to its end, so that none of it is ever taken for a command.</summary>
internal sealed partial class ImapSession
{
    private async Task<bool> AppendAsync(string tag, ImapCommand append, ImapLiteralMarker literal)
    {
        Target? target = null;
        string? refusal = null;
        try
        {
            if (!await VerifiedAsync())
                refusal = "NO [UNAVAILABLE] Temporary failure, try again later";
            else if (literal.Size == 0) refusal = "BAD The message is empty";
            else if ((target = await ResolveAsync(append.Mailbox)) is null) refusal = "NO [TRYCREATE] No such mailbox";
            else if (!target.Account.Writable) refusal = "NO " + Refusal(MailStoreFailure.Denied);
            else if (literal.Size > await AppendLimitAsync(target.Context)) refusal = "NO " + Refusal(MailStoreFailure.TooLarge);
            else
            {
                var quota = await Store.GetQuotaAsync(target.Context, cancel);
                if (quota.UsedBytes + literal.Size > quota.QuotaBytes || quota.Messages >= quota.QuotaMessages)
                    refusal = "NO " + Refusal(MailStoreFailure.OverQuota);
            }
        }
        catch (Exception ex) when (ex is not (Ending or OperationCanceledException or IOException)) { refusal = "NO " + Failure(ex); }

        // What does not stay in memory takes room that all sessions share: promised before the message is asked for.
        var spills = refusal is null && literal.Size > BufferedBytes;
        using var room = spills ? server.Uploads.Reserve(identity!.PrincipalId, literal.Size) : null;
        if (spills && room is null) refusal = "NO [LIMIT] Too many large messages at once, try again later";

        // A client that waits to be asked simply is not.
        if (refusal is not null && !literal.NonSynchronizing)
        {
            await RefuseAsync(tag, refusal);
            return true;
        }
        if (!literal.NonSynchronizing)
        {
            response.Raw("+ Ready").End();
            await SendAsync();
            await FlushAsync();
        }
        using var buffer = refusal is null ? new MessageBuffer(BufferedBytes, Options.BufferDirectory) : null;
        var deadline = LiteralDeadline(Time.GetTimestamp(), literal.Size);
        for (var left = literal.Size; left > 0;)
        {
            await PieceAsync(deadline);
            var take = (int)Math.Min(left, connection.Buffered.Length);
            if (buffer is not null) buffer.Write(connection.Buffered[..take]);
            connection.Consume(take);
            left -= take;
        }
        var rest = await CommandLineAsync(After(TransferTimeout));
        if (rest is null || rest.Length > 0)
        {
            // Another literal that is already on its way cannot be told apart from commands.
            if (rest is not null && ImapCommandParser.FindLiteral(rest) is { NonSynchronizing: true })
                throw new Ending("literal_too_large", "Only one message per APPEND");
            await BadAsync(tag, "Only one message per APPEND");
            return true;
        }
        if (refusal is not null)
        {
            await RefuseAsync(tag, refusal);
            return true;
        }
        try
        {
            if (buffer!.Failed) throw new IOException("The message could not be buffered.");
            await using var content = buffer.OpenRead();
            var appended = await Store.AppendAsync(target!.Context, target.Folder.Id, new(content, append.Append!.Flags,
                append.Append.Keywords, append.Append.InternalDate ?? Time.GetUtcNow()), cancel);
            // Free before the client is told that it may go on.
            room?.Dispose();
            if (selection?.Folder == target.Folder.Id) await AnnounceAsync(expunge: true);
            await OkAsync(tag, $"[APPENDUID {appended.UidValidity} {appended.Uid}] APPEND completed");
        }
        catch (Exception ex) when (ex is not (Ending or OperationCanceledException)) { await NoAsync(tag, Failure(ex)); }
        return true;
    }

    private Task RefuseAsync(string tag, string refusal) =>
        refusal.StartsWith("BAD ", StringComparison.Ordinal) ? BadAsync(tag, refusal[4..]) : NoAsync(tag, refusal[3..]);

    private string Failure(Exception ex)
    {
        if (ex is MailStoreException refused) return Refusal(refused.Failure);
        server.Logger.LogWarning("IMAP session {Session}: a command failed: {Error}.", id, ex.GetType().Name);
        return "[UNAVAILABLE] Temporary failure, try again later";
    }
}
