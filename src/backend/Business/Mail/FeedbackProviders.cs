using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <param name="BounceHost">Reports are sent to fbl@ this name; null until the platform has one.</param>
public sealed record FeedbackProviderList(IReadOnlyList<string> Providers, string? BounceHost, long Version);

/// <summary>Platform administration of the providers whose complaint reports are believed; the database checks the
/// actor again.</summary>
public interface IFeedbackProviderStore
{
    /// <returns>Null when the actor is not the platform administrator.</returns>
    Task<FeedbackProviderList?> ReadAsync(MembershipActor actor, CancellationToken ct);
    Task<DirectOutcome> SaveAsync(MembershipActor actor, IReadOnlyList<string> providers, long expectedVersion,
        CancellationToken ct);
}

public sealed class FeedbackProviderService(IFeedbackProviderStore store)
{
    public Task<FeedbackProviderList?> ReadAsync(MembershipActor actor, CancellationToken ct) => store.ReadAsync(actor, ct);

    public Task<DirectOutcome> SaveAsync(MembershipActor actor, IReadOnlyList<string?>? providers, long? expectedVersion,
        CancellationToken ct)
    {
        var parsed = providers?.Count <= FeedbackProvider.Maximum ? providers.Select(FeedbackProvider.Parse).ToArray() : null;
        return parsed is null || parsed.Any(x => x is null) || expectedVersion is not (>= 0 and < long.MaxValue)
            ? Task.FromResult(DirectOutcome.Invalid)
            : store.SaveAsync(actor, parsed.Select(x => x!.ToString()).Distinct().ToArray(), expectedVersion.Value, ct);
    }
}
