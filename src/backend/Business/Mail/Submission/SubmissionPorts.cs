using Rystem.CommunicationServices.Business.Mail.Authentication;

namespace Rystem.CommunicationServices.Business.Mail.Submission;

public enum SubmissionStatus
{
    // As the database answers.
    Accepted = 0, NotAuthorized = 1, Suppressed = 2, OnHold = 3, PrincipalLimit = 4, OrganizationBusy = 5,
    TransportUnavailable = 6, DomainNotReady = 7, SubscriptionInactive = 9, ServiceArchived = 10,
    SendingPaused = 11, SendingLimit = 12, TooManyRecipients = 13,
    // Decided here.
    Author, Malformed, NotAscii, HeaderTooLarge, TooLarge, Infected, ScanUnavailable, Unavailable,
    ContentRejected, ContentUnchecked
}

/// <param name="Scan">Whether the organization requires a malware scan.</param>
/// <param name="Sender">The address of the sending identity, as it is configured.</param>
public sealed record SubmissionCheck(SubmissionStatus Status, bool Scan = false, string? Sender = null)
{
    public override string ToString() => $"SubmissionCheck {Status}";
}

/// <summary>Every envelope recipient once, by the header that names it; who no header names is a blind copy.</summary>
public sealed record RecipientRoles(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc)
{
    public override string ToString() => "RecipientRoles [redacted]";
}

/// <summary>A message whose bytes are already in the content store.</summary>
/// <param name="NotJudged">No content filter could be reached about it: acceptance counts it (015).</param>
public sealed record StoredSubmission(Guid ContentId, long Length, string Sha256, byte[] Envelope, string From,
    RecipientRoles Recipients, bool NotJudged = false)
{
    public override string ToString() => "StoredSubmission [redacted]";
}

/// <summary>Submission through restricted functions (008-FR-030): each call decides again, under the organization's
/// lock where it writes.</summary>
public interface ISubmissionStore
{
    /// <summary>Whether this principal may send as this address to these recipients now; none asks about the sender.</summary>
    Task<SubmissionCheck> CheckAsync(Guid tenantId, Guid principalId, string from, IReadOnlyList<string> recipients,
        CancellationToken ct);

    /// <summary>Whether a message of this many recipients fits the organization's allowance now.</summary>
    Task<SubmissionStatus> FitsAsync(Guid tenantId, int recipients, CancellationToken ct);

    /// <summary>Counts a message of this principal that the content filter refused.</summary>
    Task ContentRefusedAsync(Guid tenantId, Guid principalId, CancellationToken ct);

    /// <summary>The record of a content object, made before the object.</summary>
    Task<Guid?> ReserveContentAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Queues the message. Accepted means it is committed.</summary>
    Task<(SubmissionStatus Status, Guid? MessageId)> EnqueueAsync(Guid tenantId, Guid principalId,
        StoredSubmission message, CancellationToken ct);
}

/// <summary>Reads a message the way it will later be signed and sent.</summary>
public interface ISubmittedMimeReader
{
    /// <returns>Null when these exact bytes cannot be sent.</returns>
    RecipientRoles? Read(byte[] mime, IReadOnlyList<string> recipients);
}

public sealed record SubmissionOutcome(SubmissionStatus Status, Guid? MessageId = null);
