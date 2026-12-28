using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

// The message of a claimed delivery, with its lease.
public sealed record OutboxLeaseReference(Guid TenantId, Guid MessageId, [property:JsonIgnore] Guid LeaseId)
{
    public override string ToString() => "OutboxLeaseReference [redacted]";
}

public sealed record OutboxLease(OutboxLeaseReference Reference, DateTimeOffset LeaseUntil, int AttemptCount,
    [property:JsonIgnore] ApiKeySendFence Fence, [property:JsonIgnore] EmailSubmission Submission,
    [property:JsonIgnore] string? FromDisplayName = null)
{
    public override string ToString() => "OutboxLease [redacted]";
}

// Derived only from the persisted lease. This is data, not permission to transmit.
public sealed class OutboundEnvelope
{
    private OutboundEnvelope(Guid messageId,string from,string? fromDisplayName,string domain,EmailSubmission submission)
    {
        MessageId=messageId;
        From=from;
        FromDisplayName=fromDisplayName;
        InternetMessageId=messageId.ToString("N")+"@"+domain;
        Stored=submission.IsStored;
        Recipients=Array.AsReadOnly(submission.EnvelopeRecipients.ToArray());
        To=Array.AsReadOnly(submission.Recipients.ToArray());
        Cc=Array.AsReadOnly(submission.Cc.ToArray());
        ReplyTo=Array.AsReadOnly(submission.ReplyTo.ToArray());
        ListUnsubscribe=UnsubscribeHeaders.Value(submission.UnsubscribeUrl,submission.Unsubscribe?.Mailto);
        OneClick=submission.UnsubscribeUrl is not null;
        Attachments=Array.AsReadOnly(submission.Attachments.Select(x=>x.Descriptor!).ToArray());
    }

    public Guid MessageId { get; }
    /// <summary>The message is the stored MIME of a mail client, not one composed here.</summary>
    public bool Stored { get; }
    [JsonIgnore] public string From { get; }
    /// <summary>The sender's configured name at acceptance, or null for the bare address.</summary>
    [JsonIgnore] public string? FromDisplayName { get; }
    [JsonIgnore] public string InternetMessageId { get; }
    /// <summary>Every transport recipient, in To, Cc, Bcc order. Bcc has no other representation.</summary>
    [JsonIgnore] public IReadOnlyList<string> Recipients { get; }
    [JsonIgnore] public IReadOnlyList<string> To { get; }
    [JsonIgnore] public IReadOnlyList<string> Cc { get; }
    [JsonIgnore] public IReadOnlyList<string> ReplyTo { get; }
    /// <summary>The List-Unsubscribe value, or null when the message has none.</summary>
    [JsonIgnore] public string? ListUnsubscribe { get; }
    /// <summary>The header has an HTTPS URL, so it announces the one-click POST of RFC 8058.</summary>
    public bool OneClick { get; }
    /// <summary>The files of the message, in the order they were accepted.</summary>
    [JsonIgnore] public IReadOnlyList<AttachmentDescriptor> Attachments { get; }
    public bool Matches(OutboundEnvelope other) =>
        MessageId==other.MessageId && Stored==other.Stored &&
        string.Equals(From,other.From,StringComparison.Ordinal) &&
        string.Equals(FromDisplayName,other.FromDisplayName,StringComparison.Ordinal) &&
        string.Equals(InternetMessageId,other.InternetMessageId,StringComparison.Ordinal) &&
        Recipients.SequenceEqual(other.Recipients,StringComparer.Ordinal) &&
        To.SequenceEqual(other.To,StringComparer.Ordinal) &&
        Cc.SequenceEqual(other.Cc,StringComparer.Ordinal) &&
        ReplyTo.SequenceEqual(other.ReplyTo,StringComparer.Ordinal) &&
        OneClick==other.OneClick && string.Equals(ListUnsubscribe,other.ListUnsubscribe,StringComparison.Ordinal) &&
        Attachments.SequenceEqual(other.Attachments);
    public override string ToString() => "OutboundEnvelope [redacted]";

    public static OutboundEnvelope? TryCreate(OutboxLease lease,DomainAdmissionPolicy policy)
    {
        if (lease is null || lease.Reference.MessageId==Guid.Empty || lease.Reference.LeaseId==Guid.Empty ||
            lease.Reference.TenantId!=lease.Fence.TenantId || lease.AttemptCount<1 ||
            lease.Submission.SenderId!=lease.Fence.SenderId || lease.Submission.IsStored!=lease.Fence.Mailbox ||
            !string.Equals(lease.Submission.From,lease.Fence.Address,StringComparison.Ordinal) ||
            !string.Equals(lease.FromDisplayName,SenderDisplayName.Normalize(lease.FromDisplayName),StringComparison.Ordinal) ||
            // A file name that was erased leaves nothing to send.
            lease.Submission.Attachments.Any(x=>x.Descriptor is null) ||
            !ApiKeySendAuthorizationService.IsEligible(lease.Fence,policy)) return null;
        return new(lease.Reference.MessageId,lease.Fence.Address,lease.FromDisplayName,lease.Fence.DomainName,lease.Submission);
    }
}

// An immutable bounded message: bytes, or with attachments a spool. Only trusted internal composer/signer may
// construct or replace MIME. No assertion that it is signed or that authorization is current.
public sealed class OutboundEmail : IDisposable
{
    public const int MaximumMimeBytes=128*1024;
    /// <summary>A submitted message of 10 MiB with the headers and signature added to it.</summary>
    public const int MaximumStoredMimeBytes=10*1024*1024+64*1024;
    /// <summary>Attachments of 50 MiB together in base64, with the text, the headers and the signature.</summary>
    public const int MaximumAttachmentMimeBytes=72*1024*1024;
    private readonly byte[]? mime;
    private readonly IOutboundMime? spooled;

    public OutboundEmail(OutboundEnvelope envelope,byte[] mime)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(mime);
        if(envelope.Attachments.Count>0 || mime.Length==0 ||
            mime.Length>(envelope.Stored?MaximumStoredMimeBytes:MaximumMimeBytes))
            throw new ArgumentException("Invalid outbound MIME size.",nameof(mime));
        Envelope=envelope;
        this.mime=(byte[])mime.Clone();
    }

    /// <summary>A message with attachments, which this email now owns.</summary>
    public OutboundEmail(OutboundEnvelope envelope,IOutboundMime mime)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(mime);
        if(envelope.Attachments.Count==0 || mime.Length is <=0 or >MaximumAttachmentMimeBytes)
            throw new ArgumentException("Invalid outbound MIME size.",nameof(mime));
        Envelope=envelope;
        spooled=mime;
    }

    [JsonIgnore] public OutboundEnvelope Envelope { get; }
    public long Length => mime?.Length??spooled!.Length;

    /// <summary>A read-only, seekable view from the start.</summary>
    public Stream Open() => spooled?.Open()??new MemoryStream(mime!,writable:false);

    public byte[] CopyMime()
    {
        if(mime is not null) return (byte[])mime.Clone();
        var copy=new byte[Length];
        using var stream=Open();
        stream.ReadExactly(copy);
        return copy;
    }

    /// <summary>The time a send is given beyond that of a small message: what is larger than a composed message may be,
    /// at 64 KiB a second, five minutes at most so that it stays inside the lease of the handoff.</summary>
    public static TimeSpan ExtraSendTime(long bytes) =>
        TimeSpan.FromSeconds(Math.Clamp((bytes-MaximumMimeBytes)/(64d*1024),0,300));
    public OutboundEmail WithSignedMime(byte[] signedMime) => new(Envelope,signedMime);
    public OutboundEmail WithSignedMime(IOutboundMime signedMime) => new(Envelope,signedMime);
    public void Dispose() => spooled?.Dispose();
    public override string ToString() => "OutboundEmail [redacted]";
}

/// <summary>The content of one attachment, read forward from where it is stored as often as it is opened.</summary>
public sealed record AttachmentContent(AttachmentDescriptor Descriptor,Func<CancellationToken,Task<Stream>> Open)
{
    public override string ToString() => "AttachmentContent [redacted]";
}

public interface IEmailMimeComposer
{
    OutboundEmail? Compose(OutboxLease lease,DateTimeOffset serverDate);

    /// <summary>Waits for room to write and sign a message with these files; disposing the result gives it back.</summary>
    Task<IDisposable?> RoomAsync(IReadOnlyList<AttachmentDescriptor> attachments,CancellationToken ct) =>
        Task.FromResult<IDisposable?>(null);

    /// <summary>A message with attachments, whose content is read while it is written.</summary>
    Task<OutboundEmail?> ComposeAsync(OutboxLease lease,DateTimeOffset serverDate,
        IReadOnlyList<AttachmentContent> attachments,CancellationToken ct) =>
        Task.FromResult(attachments.Count==0?Compose(lease,serverDate):null);
}
