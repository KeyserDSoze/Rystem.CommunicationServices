using System.Text;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Business.Templates;

/// <summary>A version with what its content says about itself.</summary>
public sealed record TemplateVersionView(DomainStatus Status, StoredTemplateVersion? Version = null,
    IReadOnlyList<string>? Variables = null, IReadOnlyList<string>? Warnings = null,
    DomainReason Reason = DomainReason.None, TemplateCompileError? Error = null)
{
    public IReadOnlyList<string> Lists { get; init; } = [];
    public IReadOnlyList<string> Flags { get; init; } = [];
}

/// <summary>A stored version written with supplied values, as a message accepted now would be.</summary>
public sealed record TemplatePreviewResult(DomainStatus Status, StoredTemplateVersion? Version = null,
    TemplateRendering? Rendering = null, bool TextGenerated = false, IReadOnlyList<string>? Warnings = null,
    TemplateCompileError? Error = null);

/// <summary>Template administration: what may be stored or published is decided here.</summary>
public sealed class TemplateService(ITemplateStore store, TemplateCompiler compiler)
{
    public const int MaximumSampleVariableBytes = 16 * 1024;
    public const int MaximumRestrictionEntries = 100;

    public Task<TemplateListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null) =>
        limit is < 1 or > 100 ? Task.FromResult(new TemplateListResult(DomainStatus.Invalid))
            : store.ListAsync(actor, after, limit, ct, serviceId);

    public Task<TemplateResult> GetAsync(MembershipActor actor, Guid templateId, CancellationToken ct) =>
        store.GetAsync(actor, templateId, ct);

    public async Task<TemplateVersionView> GetVersionAsync(MembershipActor actor, Guid templateId, int number,
        CancellationToken ct) => Describe(await store.GetVersionAsync(actor, templateId, number, ct));

    /// <summary>What preview and test send show for the unsubscribe link: they offer nothing to unsubscribe from.</summary>
    public const string InertUnsubscribeUrl = "https://unsubscribe.invalid/preview";

    /// <summary>Renders a draft or version without storing or enqueueing anything. A draft of HTML without text gets
    /// the text part that publishing it would derive.</summary>
    public async Task<TemplatePreviewResult> PreviewAsync(MembershipActor actor, Guid templateId, int number,
        TemplateVariables variables, CancellationToken ct)
    {
        if (number < 1) return new(DomainStatus.Invalid);
        var found = await store.GetVersionAsync(actor, templateId, number, ct);
        if (found.Status != DomainStatus.Success) return new(found.Status);
        if (found.Version!.Content is not { } content)
            return new(DomainStatus.Invalid, Error: new("subject", "empty_part", 1, 1));
        if (content.Html is not null && content.Text is null)
        {
            var derived = compiler.DeriveText(content.Html);
            if (derived.Error is { } failure) return new(DomainStatus.Invalid, Error: failure);
            content = content with { Text = derived.Text, TextGenerated = true };
        }
        var compiled = compiler.Compile(new(content.Subject, content.Html, content.Text));
        if (compiled.Error is { } error) return new(DomainStatus.Invalid, Error: error);
        return new(DomainStatus.Success, found.Version,
            TemplateRendering.Render(compiled.Template!, variables, InertUnsubscribeUrl),
            content.TextGenerated, Warnings(compiled.Template!, content));
    }

    public Task<TemplateResult> CreateAsync(MembershipActor actor, string? name, CancellationToken ct, Guid? serviceId = null) =>
        SenderGroupName.IsValid(name) ? store.CreateAsync(actor, Guid.NewGuid(), name!, ct, serviceId) : Invalid();

    public Task<TemplateResult> CreateDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        int? fromVersion, CancellationToken ct) =>
        expectedRevision < 0 || fromVersion < 1 ? Invalid()
            : store.CreateDraftAsync(actor, templateId, expectedRevision, fromVersion, ct);

    /// <summary>A draft that does not compile is not stored.</summary>
    public async Task<TemplateVersionView> SaveDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        TemplateSource source, string? sampleVariables, CancellationToken ct)
    {
        if (expectedRevision < 0 || sampleVariables is not null &&
            Encoding.UTF8.GetByteCount(sampleVariables) > MaximumSampleVariableBytes)
            return new(DomainStatus.Invalid);
        var content = new TemplateContent(source.Subject, NullIfEmpty(source.Html), NullIfEmpty(source.Text), false);
        if (compiler.Compile(source).Error is { } error) return new(DomainStatus.Invalid, Error: error);
        return Describe(await store.SaveDraftAsync(actor, templateId, expectedRevision, content, sampleVariables, ct));
    }

    public Task<TemplateResult> DeleteDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        CancellationToken ct) =>
        expectedRevision < 0 ? Invalid() : store.DeleteDraftAsync(actor, templateId, expectedRevision, ct);

    /// <summary>Publishes the saved draft, deriving the text part of HTML that has none.</summary>
    public async Task<TemplateResult> PublishAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        CancellationToken ct)
    {
        if (expectedRevision < 0) return new(DomainStatus.Invalid);
        var found = await store.GetAsync(actor, templateId, ct);
        if (found.Status != DomainStatus.Success) return found;
        if (found.Template!.Summary.Archived) return new(DomainStatus.Conflict);
        if (found.Template.Summary.DraftVersion is not int number) return new(DomainStatus.NotFound);
        var draft = await store.GetVersionAsync(actor, templateId, number, ct);
        if (draft.Status != DomainStatus.Success) return new(draft.Status);
        // The store compares the revision again under the lock, so what was checked here is what gets published.
        if (draft.Version!.Version.Revision != expectedRevision)
            return new(DomainStatus.Conflict, Reason: DomainReason.VersionConflict);
        if (draft.Version.Content is not { } content)
            return new(DomainStatus.Invalid, Error: new("subject", "empty_part", 1, 1));
        if (content.Html is not null && content.Text is null)
        {
            var derived = compiler.DeriveText(content.Html);
            if (derived.Error is { } failure) return new(DomainStatus.Invalid, Error: failure);
            content = content with { Text = derived.Text, TextGenerated = true };
        }
        var compiled = compiler.Compile(new(content.Subject, content.Html, content.Text));
        if (compiled.Error is { } error) return new(DomainStatus.Invalid, Error: error);
        var published = await store.PublishAsync(actor, templateId, expectedRevision, content, ct);
        return published.Status == DomainStatus.Success
            ? published with { Warnings = Warnings(compiled.Template!, content) } : published;
    }

    public Task<TemplateResult> ActivateAsync(MembershipActor actor, Guid templateId, long expectedRevision, int number,
        CancellationToken ct) =>
        expectedRevision < 0 || number < 1 ? Invalid()
            : store.ActivateAsync(actor, templateId, expectedRevision, number, ct);

    public Task<TemplateResult> RetireAsync(MembershipActor actor, Guid templateId, long expectedRevision, int number,
        CancellationToken ct) =>
        expectedRevision < 0 || number < 1 ? Invalid()
            : store.RetireAsync(actor, templateId, expectedRevision, number, ct);

    /// <summary>A list is given only for the side that is not open to all; an empty one allows nobody.</summary>
    public Task<TemplateResult> SetUsageAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        TemplateUsage usage, CancellationToken ct)
    {
        static bool Valid(bool all, IReadOnlyList<Guid> ids) =>
            ids.Count <= MaximumRestrictionEntries && (!all || ids.Count == 0) && !ids.Contains(Guid.Empty);
        if (expectedRevision < 0 || !Valid(usage.AllSenders, usage.SenderIds) || !Valid(usage.AllKeys, usage.KeyIds))
            return Invalid();
        return store.SetUsageAsync(actor, templateId, expectedRevision,
            usage with { SenderIds = usage.SenderIds.Distinct().ToArray(), KeyIds = usage.KeyIds.Distinct().ToArray() }, ct);
    }

    public Task<TemplateResult> ArchiveAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        CancellationToken ct) =>
        expectedRevision < 0 ? Invalid() : store.ArchiveAsync(actor, templateId, expectedRevision, ct);

    private TemplateVersionView Describe(TemplateVersionResult result)
    {
        if (result.Status != DomainStatus.Success) return new(result.Status, Reason: result.Reason, Error: result.Error);
        var content = result.Version!.Content;
        var compiled = content is null ? null : compiler.Compile(new(content.Subject, content.Html, content.Text)).Template;
        return new(result.Status, result.Version, compiled?.Variables ?? [],
            compiled is null ? [] : Warnings(compiled, content!))
        { Lists = compiled?.Lists ?? [], Flags = compiled?.Flags ?? [] };
    }

    private static IReadOnlyList<string> Warnings(CompiledTemplate compiled, TemplateContent content) =>
        content.TextGenerated ? [.. compiled.Warnings, "generated_text"] : compiled.Warnings;

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static Task<TemplateResult> Invalid() => Task.FromResult(new TemplateResult(DomainStatus.Invalid));
}
