using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Business.Templates;

public enum TemplateTestStatus
{
    Enqueued, Forbidden, NotFound, InvalidRequest, InvalidTemplate, Unrenderable, RecipientInvalid, SenderNotReady,
    SenderNotAllowed, TemplateUnavailable, VersionConflict, RequestReused, TransportNotConfigured, RecipientSuppressed,
    SendingOnHold, LimitReached, Throttled, CapacityExceeded, SenderDomainNotReady, SubscriptionInactive, ServiceArchived,
    SendingRefused, ContentRejected, ContentUnchecked
}

public sealed record TemplateTestResult(TemplateTestStatus Status, Guid? MessageId = null, TimeSpan? RetryAfter = null,
    TemplateRendering? Rendering = null, TemplateCompileError? Error = null, SendingRefusal? Refusal = null);

/// <summary>What the store compares again under the tenant lock before a rendered test is accepted.</summary>
public sealed record TemplateTestOrigin(Guid TemplateId, int Version, long Revision, byte[] RequestFingerprint);

public interface ITemplateTestSendStore
{
    Task<TemplateTestResult> EnqueueAsync(MembershipActor actor, EmailSubmission submission, TemplateTestOrigin origin,
        CancellationToken ct);

    /// <summary>What a repeat of an accepted test request is answered, without storing anything.</summary>
    /// <returns>Null when this request was not seen.</returns>
    Task<TemplateTestResult?> ReplayAsync(MembershipActor actor, EmailSubmission submission, byte[] requestFingerprint,
        CancellationToken ct);
}

/// <summary>A portal test of a draft or published version (011-FR-014): one recipient, no API key, the same
/// suppression, limits, signing and delivery as any other message.</summary>
public sealed class TemplateTestSendService(TemplateService templates, IPortalTestSendStore senders,
    ITemplateTestSendStore store, DomainAdmissionPolicy policy, OutgoingContentCheck? content = null)
{
    /// <summary>One request identifier stores one message, so a repeated click or retry cannot send twice.</summary>
    public async Task<TemplateTestResult> SendAsync(MembershipActor actor, Guid templateId, int version, Guid senderId,
        string? recipient, TemplateVariables variables, Guid requestId, CancellationToken ct)
    {
        if (version < 1 || senderId == Guid.Empty || requestId == Guid.Empty)
            return new(TemplateTestStatus.InvalidRequest);
        var preview = await templates.PreviewAsync(actor, templateId, version, variables, ct);
        if (preview.Status != DomainStatus.Success)
            return new(preview.Status switch
            {
                DomainStatus.NotFound => TemplateTestStatus.NotFound,
                DomainStatus.Invalid when preview.Error is not null => TemplateTestStatus.InvalidTemplate,
                DomainStatus.Invalid => TemplateTestStatus.InvalidRequest,
                _ => TemplateTestStatus.Forbidden
            }, Error: preview.Error);
        var rendered = preview.Rendering!;
        if (rendered.Status != TemplateRenderingStatus.Rendered)
            return new(TemplateTestStatus.Unrenderable, Rendering: rendered);
        var sender = await senders.SenderAsync(actor, senderId, ct);
        if (sender.Status != TestSendStatus.Enqueued)
            return new(sender.Status == TestSendStatus.SenderNotReady
                ? TemplateTestStatus.SenderNotReady : TemplateTestStatus.Forbidden);
        var address = sender.Address!;
        if (!policy.IsAllowed(address[(address.LastIndexOf('@') + 1)..])) return new(TemplateTestStatus.SenderNotReady);
        var submission = EmailSubmission.TryCreate(senderId, address, [recipient], rendered.Subject, rendered.Text,
            rendered.Html, "portal-template-test-" + requestId.ToString("N"));
        if (submission is null)
        {
            // The address alone tells which of the two is at fault.
            var envelope = EmailSubmission.TryCreate(senderId, address, [recipient], "check", "check", "check");
            return new(envelope is null ? TemplateTestStatus.RecipientInvalid : TemplateTestStatus.Unrenderable,
                Rendering: envelope is null ? null : new(TemplateRenderingStatus.InvalidSubject));
        }
        var fingerprint = TemplateRequestFingerprint.Compute(submission, templateId, version, variables);
        if (content is not null)
        {
            if (await store.ReplayAsync(actor, submission, fingerprint, ct) is { } replay) return replay;
            if (await senders.PrecheckAsync(actor, senderId, ct) is not { } allowed)
                return new(TemplateTestStatus.Forbidden);
            if (allowed.Refusal is { } refusal) return new(TemplateTestStatus.SendingRefused, Refusal: refusal);
            var judged = await content.JudgeAsync(actor.TenantId, submission, allowed.SenderName, ct);
            switch (judged.Decision)
            {
                case ContentDecision.Rejected:
                    await senders.ContentRefusedAsync(actor, ct);
                    return new(TemplateTestStatus.ContentRejected);
                case ContentDecision.Unavailable:
                    return new(TemplateTestStatus.ContentUnchecked);
            }
            submission = judged.Submission;
        }
        return await store.EnqueueAsync(actor, submission,
            new(templateId, version, preview.Version!.Version.Revision, fingerprint), ct);
    }
}
