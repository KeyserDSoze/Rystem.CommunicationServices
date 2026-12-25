using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Business.Templates;

public enum TemplateRenderingStatus { Rendered, MissingVariable, InvalidVariable, TooLarge, Empty, InvalidSubject }

/// <summary>A compiled template written with one set of variables, within the limits of an inline message.</summary>
public sealed record TemplateRendering(TemplateRenderingStatus Status, string? Subject = null, string? Html = null,
    string? Text = null, string? Variable = null)
{
    public override string ToString() => "TemplateRendering " + Status;

    public static TemplateRendering Render(CompiledTemplate template, TemplateVariables variables,
        string? unsubscribeUrl = null)
    {
        var subject = Part(template.Subject, variables, EmailSubmission.MaximumSubjectBytes,
            TemplateRenderingStatus.InvalidSubject, TemplateRenderingStatus.InvalidSubject, null);
        if (subject.Failure is not null) return subject.Failure;
        var html = Part(template.Html, variables, EmailSubmission.MaximumBodyBytes,
            TemplateRenderingStatus.TooLarge, TemplateRenderingStatus.Empty, unsubscribeUrl);
        if (html.Failure is not null) return html.Failure;
        var text = Part(template.Text, variables, EmailSubmission.MaximumBodyBytes,
            TemplateRenderingStatus.TooLarge, TemplateRenderingStatus.Empty, unsubscribeUrl);
        return text.Failure ?? new(TemplateRenderingStatus.Rendered, subject.Output, html.Output, text.Output);
    }

    private static (string? Output, TemplateRendering? Failure) Part(TemplatePart? part, TemplateVariables variables,
        int maximumBytes, TemplateRenderingStatus tooLarge, TemplateRenderingStatus empty, string? unsubscribeUrl)
    {
        if (part is null) return default;
        var result = TemplateRenderer.Render(part.Document, part.Escapes, variables, maximumBytes, unsubscribeUrl);
        return result.Status switch
        {
            TemplateRenderStatus.Rendered when !string.IsNullOrWhiteSpace(result.Output) => (result.Output, null),
            TemplateRenderStatus.Rendered => (null, new(empty)),
            TemplateRenderStatus.MissingVariable =>
                (null, new(TemplateRenderingStatus.MissingVariable, Variable: result.Variable)),
            TemplateRenderStatus.InvalidVariable =>
                (null, new(TemplateRenderingStatus.InvalidVariable, Variable: result.Variable)),
            _ => (null, new(tooLarge))
        };
    }
}
