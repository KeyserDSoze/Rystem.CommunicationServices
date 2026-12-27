using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>What a report says about a recipient, in the words the database records.</summary>
public enum FeedbackOutcome { Delayed = 1, Bounced = 2, NoSuchMailbox = 3 }

public enum FeedbackRecordStatus { NoMatch = 0, Recorded = 1, Unchanged = 2, NotYet = 3 }

public interface IReturnPathStore
{
    Task<bool> AcceptsHostAsync(string host, CancellationToken ct);
    Task<FeedbackRecordStatus> RecordAsync(Guid token, string host, string address, bool onlyRecipient,
        FeedbackOutcome outcome, CancellationToken ct);
}

/// <summary>Reads the delivery status of an Internet report. It proves nothing about who wrote it.</summary>
public interface IDeliveryReportReader
{
    /// <returns>Null when the message is not a delivery status report.</returns>
    Task<IReadOnlyList<DsnRecipient>?> ReadAsync(Stream message, CancellationToken ct);
}

/// <summary>The lower-trust path of reports that come from the Internet (004-FR-032 keeps the private channel apart).
/// For a delivery report the return-path token is the only evidence: it proves that the reporter saw the envelope, so a
/// report can change only the recipients of that token, and only "no such mailbox" suppresses one (002-FR-033).
/// Complaint reports are trusted by their signature instead, and the address they arrive at plays no part.</summary>
public sealed class FeedbackReportService(IReturnPathStore store, IDeliveryReportReader reader, ComplaintService complaints)
    : IFeedbackReportHandler
{
    private const int Concurrent = 8;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    // A report may be as large as the listener allows, and reading one holds several times that.
    private readonly SemaphoreSlim reading = new(Concurrent);

    public async Task<bool> AcceptsRecipientAsync(string address, CancellationToken ct) =>
        ReturnPathAddress.TryRead(address, out _, out var host) ? await store.AcceptsHostAsync(host, ct)
            : ComplaintAddress.TryRead(address, out var complaintHost) &&
              await complaints.AcceptsHostAsync(complaintHost, ct);

    public async Task<FeedbackResult> HandleAsync(string recipientAddress, Stream message, CancellationToken ct)
    {
        Guid? token = null;
        string? host = null;
        if (ReturnPathAddress.TryRead(recipientAddress, out var found, out var pathHost))
        {
            if (found == Guid.Empty) return FeedbackResult.Ignored;
            (token, host) = (found, pathHost);
        }
        else if (!ComplaintAddress.TryRead(recipientAddress, out _)) return FeedbackResult.Rejected;
        if (!await reading.WaitAsync(Patience, ct)) return FeedbackResult.Retry;
        try
        {
            if (token is { } path && await reader.ReadAsync(message, ct) is { } recipients)
                return await DeliveryAsync(path, host!, recipients, ct);
            return await complaints.HandleAsync(message, ct);
        }
        // Each record is durable and repeating it changes nothing, so the whole report can come again.
        catch (Exception) when (!ct.IsCancellationRequested) { return FeedbackResult.Retry; }
        finally { reading.Release(); }
    }

    private async Task<FeedbackResult> DeliveryAsync(Guid token, string host, IReadOnlyList<DsnRecipient> recipients,
        CancellationToken ct)
    {
        var applied = false;
        foreach (var recipient in recipients)
        {
            FeedbackOutcome? outcome = recipient.Action switch
            {
                DsnAction.Failed when recipient.Status == "5.1.1" => FeedbackOutcome.NoSuchMailbox,
                DsnAction.Failed => FeedbackOutcome.Bounced,
                DsnAction.Delayed when recipient.Status != "5.1.1" => FeedbackOutcome.Delayed,
                _ => null
            };
            if (outcome is not { } kind || SenderAddress.Normalize(recipient.Address) is not { } address) continue;
            switch (await store.RecordAsync(token, host, address.ToLowerInvariant(), recipients.Count == 1, kind, ct))
            {
                case FeedbackRecordStatus.NotYet: return FeedbackResult.Retry;
                case FeedbackRecordStatus.Recorded or FeedbackRecordStatus.Unchanged: applied = true; break;
            }
        }
        return applied ? FeedbackResult.Applied : FeedbackResult.Ignored;
    }
}
