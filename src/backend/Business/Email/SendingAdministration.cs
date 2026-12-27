using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

/// <summary>As the database answers a change.</summary>
public enum SendingChangeStatus { Forbidden = 0, Done = 1, Conflict = 2, NotFound = 3, Invalid = 4, VersionConflict = 5 }

/// <summary>The operator's defaults; the database holds their ranges.</summary>
public sealed record SendingSettings(int? StartingPerHour, int? StartingPerDay, int? StandardPerHour, int? StandardPerDay,
    int? PerMessage, bool? AutoPause, int? WindowHours, int? MinimumSample, int? MinimumHard, int? HardPercent,
    int? ComplaintWindowHours, int? MinimumComplaints, int? ComplaintPerMille);

public interface ISendingAdministrationStore
{
    /// <summary>The organization's own view as JSON; null unless the actor administers it now.</summary>
    Task<string?> ViewAsync(MembershipActor actor, CancellationToken ct);
    /// <summary>Every organization as JSON; null unless the actor is the platform operator now.</summary>
    Task<string?> OverviewAsync(MembershipActor actor, CancellationToken ct);
    Task<SendingChangeStatus> SaveSettingsAsync(MembershipActor actor, long version, SendingSettings settings,
        CancellationToken ct);
    Task<SendingChangeStatus> SaveLimitsAsync(MembershipActor actor, Guid organization, long version, bool standard,
        int? perHour, int? perDay, CancellationToken ct);
    Task<SendingChangeStatus> PauseAsync(MembershipActor actor, Guid organization, long version, string reason,
        CancellationToken ct);
    Task<SendingChangeStatus> ReleaseAsync(MembershipActor actor, Guid organization, long version, string reason,
        CancellationToken ct);
}

/// <summary>The operator's management of limits and pauses (015-US-04). The database decides who may, and records it.</summary>
public sealed class SendingAdministrationService(ISendingAdministrationStore store)
{
    public const string Starting = "starting", Standard = "standard";

    public Task<SendingChangeStatus> SaveLimitsAsync(MembershipActor actor, Guid organization, long version, string? level,
        int? perHour, int? perDay, CancellationToken ct) => level is Starting or Standard
        ? store.SaveLimitsAsync(actor, organization, version, level == Standard, perHour, perDay, ct)
        : Task.FromResult(SendingChangeStatus.Invalid);

    public Task<SendingChangeStatus> PauseAsync(MembershipActor actor, Guid organization, long version, string? reason,
        CancellationToken ct) => SendingRules.IsReason(reason)
        ? store.PauseAsync(actor, organization, version, reason!, ct)
        : Task.FromResult(SendingChangeStatus.Invalid);

    public Task<SendingChangeStatus> ReleaseAsync(MembershipActor actor, Guid organization, long version, string? reason,
        CancellationToken ct) => SendingRules.IsReason(reason)
        ? store.ReleaseAsync(actor, organization, version, reason!, ct)
        : Task.FromResult(SendingChangeStatus.Invalid);
}
