using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail.Submission;

namespace Rystem.CommunicationServices.Business.Mail.Submission;

/// <summary>Takes one authenticated message into the outbox (008-US-05). Accepted is answered only after the commit.</summary>
public sealed class SubmissionService(ISubmissionStore store, IContentStore content, IContentScanner? scanner,
    ISubmittedMimeReader mime, TimeProvider clock, OutgoingContentCheck? filter = null)
{
    /// <summary>What a DKIM signature covers here; below the 72 MiB planned for mailbox messages.</summary>
    public const int MaximumMessageBytes = 10 * 1024 * 1024;

    /// <summary>Whether the user may send as this address to these recipients now; none asks about the sender.</summary>
    public async Task<SubmissionStatus> CheckAsync(MailIdentity identity, string from, IReadOnlyList<string> recipients,
        CancellationToken ct)
    {
        if (SenderAddress.Normalize(from) is not { } sender || Normalize(recipients) is not { } addresses)
            return SubmissionStatus.NotAuthorized;
        return (await store.CheckAsync(identity.TenantId, identity.PrincipalId, sender, addresses, ct)).Status;
    }

    public async Task<SubmissionOutcome> SubmitAsync(MailIdentity identity, string from, IReadOnlyList<string> recipients,
        ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        static SubmissionOutcome Refused(SubmissionStatus status) => new(status);
        if (data.Length > MaximumMessageBytes) return Refused(SubmissionStatus.TooLarge);
        if (SenderAddress.Normalize(from) is not { } sender || Normalize(recipients) is not { Length: > 0 } addresses)
            return Refused(SubmissionStatus.NotAuthorized);
        var check = await store.CheckAsync(identity.TenantId, identity.PrincipalId, sender, addresses, ct);
        if (check.Status != SubmissionStatus.Accepted) return Refused(check.Status);
        // The door only asks whether anything is left: a message that does not fit whole is not scanned or stored.
        var fits = await store.FitsAsync(identity.TenantId, addresses.Length, ct);
        if (fits != SubmissionStatus.Accepted) return Refused(fits);

        var header = SubmissionHeaders.Prepare(data.Span, sender, clock.GetUtcNow());
        if (header.Message is not { } message)
            return Refused(header.Refusal switch
            {
                SubmissionRefusal.Author => SubmissionStatus.Author,
                SubmissionRefusal.NotAscii => SubmissionStatus.NotAscii,
                SubmissionRefusal.HeaderTooLarge => SubmissionStatus.HeaderTooLarge,
                _ => SubmissionStatus.Malformed
            });
        if (mime.Read(message, addresses) is not { } roles) return Refused(SubmissionStatus.Malformed);
        if (check.Scan)
        {
            var outcome = scanner is null ? ContentScanOutcome.Unavailable
                : await scanner.ScanAsync(new MemoryStream(message, writable: false), ct);
            if (outcome != ContentScanOutcome.Clean)
                return Refused(outcome == ContentScanOutcome.Infected ? SubmissionStatus.Infected : SubmissionStatus.ScanUnavailable);
        }
        // Before anything is stored: a refused message leaves only its count.
        var notJudged = false;
        if (filter is not null)
            switch (await filter.CheckAsync(identity.TenantId, message, ct))
            {
                case ContentDecision.AcceptedUnchecked:
                    notJudged = true;
                    break;
                case ContentDecision.Rejected:
                    await store.ContentRefusedAsync(identity.TenantId, identity.PrincipalId, ct);
                    return Refused(SubmissionStatus.ContentRejected);
                case ContentDecision.Unavailable:
                    return Refused(SubmissionStatus.ContentUnchecked);
            }

        // The record comes before the object, so an abandoned upload is found and removed.
        if (await store.ReserveContentAsync(identity.TenantId, ct) is not { } contentId)
            return Refused(SubmissionStatus.NotAuthorized);
        ContentReference reference;
        try
        {
            using var stream = new MemoryStream(message, writable: false);
            reference = await content.PutAsync(new(identity.TenantId, contentId), stream, message.Length, ct);
        }
        catch (ContentUnavailableException) { return Refused(SubmissionStatus.Unavailable); }
        var (status, id) = await store.EnqueueAsync(identity.TenantId, identity.PrincipalId,
            new(contentId, reference.Length, reference.Sha256, reference.Envelope, sender, roles, notJudged), ct);
        return new(status, id);
    }

    private static string[]? Normalize(IReadOnlyList<string> recipients)
    {
        var addresses = new List<string>(recipients.Count);
        foreach (var recipient in recipients)
        {
            if (SenderAddress.Normalize(recipient) is not { } address) return null;
            if (!addresses.Contains(address, StringComparer.Ordinal)) addresses.Add(address);
        }
        return addresses.Count <= EmailSubmission.MaximumRecipients ? addresses.ToArray() : null;
    }
}
