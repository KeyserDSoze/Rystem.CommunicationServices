using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Business.Templates;

public enum TemplateVersionState { Draft, Published, Retired }

public sealed record TemplateSummary(Guid Id, string Name, int? CurrentVersion, int? DraftVersion, bool Archived, long Revision,
    Guid ServiceId = default);
/// <summary>Which senders and API keys may use a template. A list is meaningful only when the matching flag is off.</summary>
public sealed record TemplateUsage(bool AllSenders, IReadOnlyList<Guid> SenderIds, bool AllKeys, IReadOnlyList<Guid> KeyIds);
public sealed record TemplateVersionSummary(int Number, TemplateVersionState State, long Revision, DateTimeOffset? PublishedAt);
public sealed record StoredTemplate(TemplateSummary Summary, TemplateUsage Usage, IReadOnlyList<TemplateVersionSummary> Versions);

public sealed record TemplateContent(string Subject, string? Html, string? Text, bool TextGenerated)
{
    public override string ToString() => "TemplateContent [redacted]";
}

/// <summary>A draft that was never saved has no content.</summary>
public sealed record StoredTemplateVersion(TemplateVersionSummary Version, TemplateContent? Content, string? SampleVariables)
{
    public override string ToString() => "StoredTemplateVersion [redacted]";
}

public sealed record TemplateResult(DomainStatus Status, StoredTemplate? Template = null,
    DomainReason Reason = DomainReason.None, TemplateCompileError? Error = null, IReadOnlyList<string>? Warnings = null);
public sealed record TemplateListResult(DomainStatus Status, IReadOnlyList<TemplateSummary>? Templates = null);
public sealed record TemplateVersionResult(DomainStatus Status, StoredTemplateVersion? Version = null,
    DomainReason Reason = DomainReason.None, TemplateCompileError? Error = null);

/// <summary>Tenant-scoped template storage. Every change locks the organization, checks the expected revision and
/// records an audit event without content.</summary>
public interface ITemplateStore
{
    Task<TemplateListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null);
    Task<TemplateResult> GetAsync(MembershipActor actor, Guid templateId, CancellationToken ct);
    Task<TemplateVersionResult> GetVersionAsync(MembershipActor actor, Guid templateId, int number, CancellationToken ct);
    Task<TemplateResult> CreateAsync(MembershipActor actor, Guid templateId, string name, CancellationToken ct,
        Guid? serviceId = null);
    Task<TemplateResult> CreateDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision, int? fromVersion,
        CancellationToken ct);
    /// <summary>Here and in delete and publish, the expected revision is the draft's.</summary>
    Task<TemplateVersionResult> SaveDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        TemplateContent content, string? sampleVariables, CancellationToken ct);
    Task<TemplateResult> DeleteDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision, CancellationToken ct);
    Task<TemplateResult> PublishAsync(MembershipActor actor, Guid templateId, long expectedRevision, TemplateContent content,
        CancellationToken ct);
    Task<TemplateResult> ActivateAsync(MembershipActor actor, Guid templateId, long expectedRevision, int number,
        CancellationToken ct);
    Task<TemplateResult> RetireAsync(MembershipActor actor, Guid templateId, long expectedRevision, int number,
        CancellationToken ct);
    Task<TemplateResult> SetUsageAsync(MembershipActor actor, Guid templateId, long expectedRevision, TemplateUsage usage,
        CancellationToken ct);
    Task<TemplateResult> ArchiveAsync(MembershipActor actor, Guid templateId, long expectedRevision, CancellationToken ct);
}
