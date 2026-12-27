using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <param name="Addresses">Besides fbl@, the addresses reports may be written to.</param>
/// <param name="BounceHost">Reports are sent to fbl@ this name; null until the platform has one.</param>
public sealed record FeedbackProviderList(IReadOnlyList<string> Providers, IReadOnlyList<string> Addresses,
    string? BounceHost, long Version);

/// <summary>Platform administration of the providers whose complaint reports are believed; the database checks the
/// actor again.</summary>
public interface IFeedbackProviderStore
{
    /// <returns>Null when the actor is not the platform administrator.</returns>
    Task<FeedbackProviderList?> ReadAsync(MembershipActor actor, CancellationToken ct);
    Task<DirectOutcome> SaveAsync(MembershipActor actor, IReadOnlyList<string> providers, IReadOnlyList<string> addresses,
        long expectedVersion, CancellationToken ct);
}

public sealed class FeedbackProviderService(IFeedbackProviderStore store)
{
    public Task<FeedbackProviderList?> ReadAsync(MembershipActor actor, CancellationToken ct) => store.ReadAsync(actor, ct);

    public Task<DirectOutcome> SaveAsync(MembershipActor actor, IReadOnlyList<string?>? providers,
        IReadOnlyList<string?>? addresses, long? expectedVersion, CancellationToken ct)
    {
        var signers = providers?.Count <= FeedbackProvider.Maximum ? providers.Select(FeedbackProvider.Parse).ToArray() : null;
        var written = addresses?.Count <= FeedbackProvider.Maximum
            ? addresses.Select(x => SenderAddress.Normalize(x?.Trim())?.ToLowerInvariant()).ToArray() : null;
        return signers is null || signers.Any(x => x is null) || written is null || written.Any(x => x is null) ||
            expectedVersion is not (>= 0 and < long.MaxValue)
            ? Task.FromResult(DirectOutcome.Invalid)
            : store.SaveAsync(actor, signers.Select(x => x!.ToString()).Distinct().ToArray(),
                written.Select(x => x!).Distinct().ToArray(), expectedVersion.Value, ct);
    }
}
