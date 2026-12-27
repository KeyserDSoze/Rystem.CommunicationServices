using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>What a content filter says of one outgoing message. Unavailable: it could not be reached and never had the
/// message. Unanswered: it gave no verdict on a message meant for it (too busy, too slow, the connection dropped).</summary>
public enum ContentVerdict { Accept, Reject, Unavailable, Unanswered }

/// <summary>Judges the content of outgoing mail for spam and abuse (015, ADR 0280). The engine is an adapter.</summary>
public interface IContentFilter
{
    /// <summary>An engine that cannot judge is no error: the verdict says why.</summary>
    /// <param name="message">A complete MIME message.</param>
    Task<ContentVerdict> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message, CancellationToken ct);
}

/// <summary>The message an API or portal request will send, written so that it can be judged before it is
/// accepted.</summary>
public interface IContentDraft
{
    byte[] Write(EmailSubmission submission);
}

/// <summary>Unavailable refuses for now; AcceptedUnchecked takes a message nothing judged.</summary>
public enum ContentDecision { Accepted, Rejected, Unavailable, AcceptedUnchecked }

/// <param name="Submission">The message to queue, marked with what was judged.</param>
public sealed record JudgedSubmission(ContentDecision Decision, EmailSubmission Submission);

/// <summary>Whether an outgoing message may be taken. Nothing is stored, counted or billed for one that may
/// not.</summary>
/// <param name="refuseWhenUnavailable">Without it, mail is taken while the filter cannot be reached. A message the
/// filter was reached about is never taken without its verdict.</param>
public sealed class OutgoingContentCheck(IContentFilter filter, IContentDraft draft, bool refuseWhenUnavailable)
{
    /// <param name="senderName">The name the sender has now.</param>
    public async Task<JudgedSubmission> JudgeAsync(Guid organizationId, EmailSubmission submission, string? senderName,
        CancellationToken ct)
    {
        var named = submission.WithSenderName(senderName);
        var decision = await CheckAsync(organizationId, draft.Write(named), ct);
        return new(decision, named.Checked(decision == ContentDecision.AcceptedUnchecked
            ? ContentCheck.NotJudged : ContentCheck.Judged));
    }

    public async Task<ContentDecision> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message,
        CancellationToken ct) => await filter.CheckAsync(organizationId, message, ct) switch
    {
        ContentVerdict.Accept => ContentDecision.Accepted,
        ContentVerdict.Reject => ContentDecision.Rejected,
        ContentVerdict.Unavailable when !refuseWhenUnavailable => ContentDecision.AcceptedUnchecked,
        _ => ContentDecision.Unavailable
    };
}
