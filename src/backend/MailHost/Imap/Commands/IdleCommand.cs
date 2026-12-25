using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Imap;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>IDLE (RFC 2177): changes are told as they happen, woken by the shared listener or found by looking now and
/// then, until the client says DONE (009-FR-016).</summary>
internal sealed partial class ImapSession
{
    private async Task IdleAsync(string tag)
    {
        var deadline = After(Options.IdleTimeout);
        response.Raw("+ idling").End();
        await SendAsync();
        await FlushAsync();
        while (connection.Buffered.IsEmpty)
        {
            // Nothing is told while it cannot be told whether the client may still see it.
            if (selection is not null && !unverified)
            {
                await LookAsync();
                await FlushAsync();
            }
            using var timer = new CancellationTokenSource();
            var poll = Task.Delay(unverified && Retry < Options.IdlePoll ? Retry : Options.IdlePoll, Time, timer.Token);
            // A notification that may not be answered now is still pending: waking for it again would spin.
            var changed = selection is null || unverified ? poll : Task.WhenAny(poll, selection.Subscription.Changed);
            while (connection.Buffered.IsEmpty && !await WaitAsync(deadline, changed)) { }
            await timer.CancelAsync();
        }
        var line = await CommandLineAsync(deadline);
        if (line is not null && Encoding.ASCII.GetString(line).Equals("DONE", StringComparison.OrdinalIgnoreCase))
            await CompleteAsync(tag, "IDLE terminated", expunge: true);
        else await BadAsync(tag, "Expected DONE");
    }

    // A look that fails is repeated later: an error response would not end the IDLE the client is in.
    private async Task LookAsync()
    {
        try { await AnnounceAsync(expunge: true); }
        catch (Exception ex) when (ex is not (Ending or OperationCanceledException or IOException) && !streaming)
        {
            server.Logger.LogWarning("IMAP session {Session} could not look for changes: {Error}.", id, ex.GetType().Name);
            response.Clear();
        }
    }
}
