using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Business.Templates;

/// <summary>The template form of a send request: who it goes to and what to render.</summary>
public sealed class TemplatedSendRequest
{
    private TemplatedSendRequest(EmailSubmission envelope, Guid templateId, int? version, TemplateVariables? variables,
        IReadOnlyList<Guid> uploads)
    {
        Uploads = uploads;
        Envelope = envelope;
        TemplateId = templateId;
        Version = version;
        Variables = variables;
    }

    /// <summary>Addresses and idempotency key as inline mail normalizes them; its content is a placeholder.</summary>
    public EmailSubmission Envelope { get; }
    public Guid TemplateId { get; }
    public int? Version { get; }
    /// <summary>Null when the caller's variables broke a bound, which is reported after authorization.</summary>
    public TemplateVariables? Variables { get; }
    /// <summary>The files of the message, in order.</summary>
    public IReadOnlyList<Guid> Uploads { get; }
    public override string ToString() => "TemplatedSendRequest [redacted]";

    public static TemplatedSendRequest? TryCreate(Guid senderId, string? from, IReadOnlyCollection<string?>? recipients,
        IReadOnlyCollection<string?>? cc, IReadOnlyCollection<string?>? bcc, IReadOnlyCollection<string?>? replyTo,
        string? idempotencyKey, Guid templateId, int? version, TemplateVariables? variables,
        UnsubscribeRequest? unsubscribe = null, IReadOnlyList<Guid>? uploads = null) =>
        templateId != Guid.Empty && version is null or >= 1 &&
        EmailSubmission.TryCreate(senderId, from, recipients, "template", "template", null, idempotencyKey, cc, bcc,
            replyTo, unsubscribe) is { } envelope
            ? new(envelope, templateId, version, variables, uploads ?? []) : null;
}

/// <summary>Renders once, before the message is stored. A replay is answered without reading the template.</summary>
public sealed class TemplatedSendService(ITemplateSendStore store, TemplateCompiler compiler, DomainAdmissionPolicy policy,
    IHostedUnsubscribeLinks? links = null, OutgoingContentCheck? content = null, bool attachments = false)
{
    public async Task<TemplatedSendResult> SendAsync(ApiKeySendFence fence, TemplatedSendRequest request, CancellationToken ct)
    {
        var envelope = request.Envelope;
        if (!ApiKeySendAuthorizationService.IsEligible(fence, policy) || fence.SenderId != envelope.SenderId ||
            !string.Equals(fence.Address, envelope.From, StringComparison.Ordinal))
            return new(TemplatedSendStatus.Denied);
        if (request.Variables is not { } variables) return new(TemplatedSendStatus.InvalidVariables);
        if (request.Uploads.Count > 0)
        {
            if (await store.ResolveUploadsAsync(fence, request.Uploads, ct) is not { } files ||
                envelope.WithAttachments(files) is not { } attached)
                return new(TemplatedSendStatus.UploadUnavailable);
            envelope = attached;
        }
        var fingerprint = TemplateRequestFingerprint.Compute(envelope, request.TemplateId, request.Version, variables);
        var replay = await store.ReplayAsync(fence, envelope.IdempotencyKey, fingerprint, ct);
        if (replay.Status != TemplatedSendStatus.New) return replay;
        if (request.Uploads.Count > 0)
        {
            if (!attachments) return new(TemplatedSendStatus.AttachmentsDisabled);
            if (envelope.Attachments.Any(x => x.Descriptor is null)) return new(TemplatedSendStatus.UploadUnavailable);
        }
        // A version that no longer compiles under the current rules is refused like any other unusable one.
        if (await store.ReadAsync(fence, request.TemplateId, request.Version, ct) is not { } published ||
            compiler.Compile(published.Source).Template is not { } template)
            return new(TemplatedSendStatus.Unavailable);

        // Issued before rendering, so that body and header carry the same link; stored only if the message is.
        string? hosted = null;
        if (envelope.Unsubscribe?.Mode == UnsubscribeMode.Hosted)
        {
            hosted = links is null ? null : await links.CreateAsync(ct);
            if (hosted is null) return new(TemplatedSendStatus.UnsubscribeUnavailable);
        }
        var rendered = TemplateRendering.Render(template, variables, hosted ?? envelope.UnsubscribeUrl ??
            (envelope.Unsubscribe?.Mailto is { } mailto ? UnsubscribeHeaders.MailtoUri(mailto) : null));
        if (rendered.Status != TemplateRenderingStatus.Rendered) return new(rendered.Status switch
        {
            TemplateRenderingStatus.MissingVariable => TemplatedSendStatus.MissingVariable,
            TemplateRenderingStatus.InvalidVariable => TemplatedSendStatus.InvalidVariable,
            TemplateRenderingStatus.TooLarge => TemplatedSendStatus.RenderedTooLarge,
            TemplateRenderingStatus.Empty => TemplatedSendStatus.RenderedEmpty,
            _ => TemplatedSendStatus.InvalidSubject
        }, Variable: rendered.Variable);
        // The last guard is the contract of inline mail itself.
        if (EmailSubmission.TryCreate(envelope.SenderId, envelope.From, envelope.Recipients.ToArray(), rendered.Subject,
                rendered.Text, rendered.Html, envelope.IdempotencyKey, envelope.Cc.ToArray(), envelope.Bcc.ToArray(),
                envelope.ReplyTo.ToArray(), envelope.Unsubscribe)?.WithAttachments(envelope.Attachments) is not { } submission)
            return new(TemplatedSendStatus.InvalidSubject);
        if (hosted is not null) submission = submission.WithUnsubscribeLink(hosted);
        if (content is not null)
        {
            if (await store.PrecheckAsync(fence, submission.EnvelopeRecipients.Count, ct) is not { } allowed)
                return new(TemplatedSendStatus.Denied);
            if (allowed.Refusal is { } refusal) return new(TemplatedSendStatus.SendingRefused, Refusal: refusal);
            var judged = await content.JudgeAsync(fence.TenantId, submission, allowed.SenderName, ct);
            switch (judged.Decision)
            {
                case ContentDecision.Rejected:
                    await store.ContentRefusedAsync(fence, ct);
                    return new(TemplatedSendStatus.ContentRejected);
                case ContentDecision.Unavailable:
                    return new(TemplatedSendStatus.ContentUnchecked);
            }
            submission = judged.Submission;
        }
        return await store.EnqueueAsync(fence, submission, request.TemplateId, published.Version, fingerprint, ct);
    }
}
