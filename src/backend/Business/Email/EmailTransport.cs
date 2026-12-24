using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

// Derived only from the persisted lease. This is data, not permission to transmit.
public sealed class OutboundEnvelope
{
    private OutboundEnvelope(Guid messageId,string from,string? fromDisplayName,string domain,EmailSubmission submission)
    {
        MessageId=messageId;
        From=from;
        FromDisplayName=fromDisplayName;
        InternetMessageId=messageId.ToString("N")+"@"+domain;
        Recipients=Array.AsReadOnly(submission.EnvelopeRecipients.ToArray());
        To=Array.AsReadOnly(submission.Recipients.ToArray());
        Cc=Array.AsReadOnly(submission.Cc.ToArray());
        ReplyTo=Array.AsReadOnly(submission.ReplyTo.ToArray());
    }

    public Guid MessageId { get; }
    [JsonIgnore] public string From { get; }
    /// <summary>The sender's configured name at acceptance, or null for the bare address.</summary>
    [JsonIgnore] public string? FromDisplayName { get; }
    [JsonIgnore] public string InternetMessageId { get; }
    /// <summary>Every transport recipient, in To, Cc, Bcc order. Bcc has no other representation.</summary>
    [JsonIgnore] public IReadOnlyList<string> Recipients { get; }
    [JsonIgnore] public IReadOnlyList<string> To { get; }
    [JsonIgnore] public IReadOnlyList<string> Cc { get; }
    [JsonIgnore] public IReadOnlyList<string> ReplyTo { get; }
    public bool Matches(OutboundEnvelope other) =>
        MessageId==other.MessageId &&
        string.Equals(From,other.From,StringComparison.Ordinal) &&
        string.Equals(FromDisplayName,other.FromDisplayName,StringComparison.Ordinal) &&
        string.Equals(InternetMessageId,other.InternetMessageId,StringComparison.Ordinal) &&
        Recipients.SequenceEqual(other.Recipients,StringComparer.Ordinal) &&
        To.SequenceEqual(other.To,StringComparer.Ordinal) &&
        Cc.SequenceEqual(other.Cc,StringComparer.Ordinal) &&
        ReplyTo.SequenceEqual(other.ReplyTo,StringComparer.Ordinal);
    public override string ToString() => "OutboundEnvelope [redacted]";

    public static OutboundEnvelope? TryCreate(OutboxLease lease,DomainAdmissionPolicy policy)
    {
        if (lease is null || lease.Reference.MessageId==Guid.Empty || lease.Reference.LeaseId==Guid.Empty ||
            lease.Reference.TenantId!=lease.Fence.TenantId || lease.AttemptCount is <1 or >5 ||
            lease.Submission.SenderId!=lease.Fence.SenderId ||
            !string.Equals(lease.Submission.From,lease.Fence.Address,StringComparison.Ordinal) ||
            !string.Equals(lease.FromDisplayName,SenderDisplayName.Normalize(lease.FromDisplayName),StringComparison.Ordinal) ||
            !ApiKeySendAuthorizationService.IsEligible(lease.Fence,policy)) return null;
        return new(lease.Reference.MessageId,lease.Fence.Address,lease.FromDisplayName,lease.Fence.DomainName,lease.Submission);
    }
}

// Immutable bounded bytes. Only trusted internal composer/signer may construct or replace MIME.
// No assertion that these bytes are signed or that authorization is current.
public sealed class OutboundEmail
{
    public const int MaximumMimeBytes=128*1024;
    private readonly byte[] mime;

    public OutboundEmail(OutboundEnvelope envelope,byte[] mime) : this(envelope,mime,null) { }

    private OutboundEmail(OutboundEnvelope envelope,byte[] mime,Guid? feedbackToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(mime);
        if(mime.Length is 0 or >MaximumMimeBytes) throw new ArgumentException("Invalid outbound MIME size.",nameof(mime));
        Envelope=envelope;
        this.mime=(byte[])mime.Clone();
        FeedbackToken=feedbackToken;
    }

    [JsonIgnore] public OutboundEnvelope Envelope { get; }
    [JsonIgnore] public Guid? FeedbackToken {get;}
    // Set only from the successful durable begin response; never from caller input.
    public OutboundEmail WithFeedbackToken(Guid token)
    {
        if(token==Guid.Empty || token==Envelope.MessageId || FeedbackToken is not null)
            throw new ArgumentException("Invalid feedback correlation.");
        return new(Envelope,mime,token);
    }

    public byte[] CopyMime() => (byte[])mime.Clone();
    public OutboundEmail WithSignedMime(byte[] signedMime) => new(Envelope,signedMime);
    public override string ToString() => "OutboundEmail [redacted]";
}

public interface IEmailMimeComposer
{
    OutboundEmail? Compose(OutboxLease lease,DateTimeOffset serverDate);
}

public enum EmailTransportOutcome { Uncertain=0, Accepted=1 }

// The caller must sign and perform the durable begin-handoff transition before invoking this port.
// Implementations must verify the exact envelope/header agreement, use a configured trusted relay,
// preserve signed content, enforce TLS/timeouts and never log payload or raw SMTP diagnostics.
// Once invoked, exceptions, cancellation or partial/ambiguous acceptance are uncertain, not retryable.
public interface IEmailTransport
{
    Task<EmailTransportOutcome> SendAsync(OutboundEmail signedEmail,CancellationToken ct);
}
