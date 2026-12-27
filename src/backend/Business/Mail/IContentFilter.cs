using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>What a content filter says of one outgoing message. Only Reject refuses it.</summary>
public enum ContentVerdict { Accept, Reject, Unavailable }

/// <summary>Judges the content of outgoing mail for spam and abuse (015, ADR 0280). The engine is an adapter.</summary>
public interface IContentFilter
{
    /// <summary>An engine that cannot answer is no error: the verdict is Unavailable.</summary>
    /// <param name="message">A complete MIME message.</param>
    Task<ContentVerdict> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message, CancellationToken ct);
}

/// <summary>The message an API or portal request will send, written so that it can be judged before it is
/// accepted.</summary>
public interface IContentDraft
{
    byte[] Write(EmailSubmission submission);
}

public enum ContentDecision { Accepted, Rejected, Unavailable }

/// <summary>Whether an outgoing message may be taken. Nothing is stored, counted or billed for one that may
/// not.</summary>
/// <param name="refuseWhenUnavailable">Without it, mail the filter could not judge is taken.</param>
public sealed class OutgoingContentCheck(IContentFilter filter, IContentDraft draft, bool refuseWhenUnavailable)
{
    public Task<ContentDecision> CheckAsync(Guid organizationId, EmailSubmission submission, CancellationToken ct) =>
        CheckAsync(organizationId, draft.Write(submission), ct);

    public async Task<ContentDecision> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message,
        CancellationToken ct) => await filter.CheckAsync(organizationId, message, ct) switch
    {
        ContentVerdict.Accept => ContentDecision.Accepted,
        ContentVerdict.Reject => ContentDecision.Rejected,
        _ => refuseWhenUnavailable ? ContentDecision.Unavailable : ContentDecision.Accepted
    };
}
