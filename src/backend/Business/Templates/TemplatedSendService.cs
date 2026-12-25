using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Business.Templates;

/// <summary>The template form of a send request: who it goes to and what to render.</summary>
public sealed class TemplatedSendRequest
{
    private TemplatedSendRequest(EmailSubmission envelope, Guid templateId, int? version, TemplateVariables? variables)
    {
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
    public override string ToString() => "TemplatedSendRequest [redacted]";

    public static TemplatedSendRequest? TryCreate(Guid senderId, string? from, IReadOnlyCollection<string?>? recipients,
        IReadOnlyCollection<string?>? cc, IReadOnlyCollection<string?>? bcc, IReadOnlyCollection<string?>? replyTo,
        string? idempotencyKey, Guid templateId, int? version, TemplateVariables? variables) =>
        templateId != Guid.Empty && version is null or >= 1 &&
        EmailSubmission.TryCreate(senderId, from, recipients, "template", "template", null, idempotencyKey, cc, bcc,
            replyTo) is { } envelope
            ? new(envelope, templateId, version, variables) : null;
}

/// <summary>Renders once, before the message is stored. A replay is answered without reading the template.</summary>
public sealed class TemplatedSendService(ITemplateSendStore store, TemplateCompiler compiler, DomainAdmissionPolicy policy)
{
    public async Task<TemplatedSendResult> SendAsync(ApiKeySendFence fence, TemplatedSendRequest request, CancellationToken ct)
    {
        var envelope = request.Envelope;
        if (!ApiKeySendAuthorizationService.IsEligible(fence, policy) || fence.SenderId != envelope.SenderId ||
            !string.Equals(fence.Address, envelope.From, StringComparison.Ordinal))
            return new(TemplatedSendStatus.Denied);
        if (request.Variables is not { } variables) return new(TemplatedSendStatus.InvalidVariables);
        var fingerprint = TemplateRequestFingerprint.Compute(envelope, request.TemplateId, request.Version, variables);
        var replay = await store.ReplayAsync(fence, envelope.IdempotencyKey, fingerprint, ct);
        if (replay.Status != TemplatedSendStatus.New) return replay;
        // A version that no longer compiles under the current rules is refused like any other unusable one.
        if (await store.ReadAsync(fence, request.TemplateId, request.Version, ct) is not { } published ||
            compiler.Compile(published.Source).Template is not { } template)
            return new(TemplatedSendStatus.Unavailable);

        var subject = Render(template.Subject, variables, EmailSubmission.MaximumSubjectBytes,
            TemplatedSendStatus.InvalidSubject, TemplatedSendStatus.InvalidSubject);
        if (subject.Failure is not null) return subject.Failure;
        var html = Render(template.Html, variables, EmailSubmission.MaximumBodyBytes,
            TemplatedSendStatus.RenderedTooLarge, TemplatedSendStatus.RenderedEmpty);
        if (html.Failure is not null) return html.Failure;
        var text = Render(template.Text, variables, EmailSubmission.MaximumBodyBytes,
            TemplatedSendStatus.RenderedTooLarge, TemplatedSendStatus.RenderedEmpty);
        if (text.Failure is not null) return text.Failure;
        // The last guard is the contract of inline mail itself.
        if (EmailSubmission.TryCreate(envelope.SenderId, envelope.From, envelope.Recipients.ToArray(), subject.Output,
                text.Output, html.Output, envelope.IdempotencyKey, envelope.Cc.ToArray(), envelope.Bcc.ToArray(),
                envelope.ReplyTo.ToArray()) is not { } submission)
            return new(TemplatedSendStatus.InvalidSubject);
        return await store.EnqueueAsync(fence, submission, request.TemplateId, published.Version, fingerprint, ct);
    }

    private static (string? Output, TemplatedSendResult? Failure) Render(TemplatePart? part, TemplateVariables variables,
        int maximumBytes, TemplatedSendStatus tooLarge, TemplatedSendStatus empty)
    {
        if (part is null) return default;
        var result = TemplateRenderer.Render(part.Document, part.Escapes, variables, maximumBytes);
        return result.Status switch
        {
            TemplateRenderStatus.Rendered when !string.IsNullOrWhiteSpace(result.Output) => (result.Output, null),
            TemplateRenderStatus.Rendered => (null, new(empty)),
            TemplateRenderStatus.MissingVariable => (null, new(TemplatedSendStatus.MissingVariable, Variable: result.Variable)),
            TemplateRenderStatus.InvalidVariable => (null, new(TemplatedSendStatus.InvalidVariable, Variable: result.Variable)),
            _ => (null, new(tooLarge))
        };
    }
}
