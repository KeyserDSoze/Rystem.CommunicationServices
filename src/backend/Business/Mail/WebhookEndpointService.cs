using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public sealed record WebhookInput(string? Url, IReadOnlyList<string>? Types, bool IncludeRecipient)
{
    public override string ToString() => "WebhookInput [redacted]";
}

/// <param name="Lab">Lab only: private destinations and any port.</param>
/// <param name="Refused">The installation's own names and addresses.</param>
public sealed record WebhookRules(bool Lab, RefusedDestinations? Refused = null);

/// <param name="Secret">The signing secret, returned this once; null unless the outcome is Done.</param>
public sealed record WebhookSecretResult(WebhookOutcome Outcome, Guid Id, string? Secret)
{
    public override string ToString() => "WebhookSecretResult [redacted]";
}

/// <summary>Endpoint administration (003-FR-006 to FR-009, FR-011, FR-017, FR-020).</summary>
public sealed class WebhookEndpointService(IWebhookEndpointStore store, IWebhookSecretProtector protector,
    IHostResolver resolver, WebhookRules rules)
{
    public const int DefaultOverlapHours = 24, MaximumOverlapHours = 168;

    public async Task<WebhookSecretResult> CreateAsync(MembershipActor actor, WebhookInput input, CancellationToken ct)
    {
        if (!ValidTypes(input.Types)) return new(WebhookOutcome.Invalid, default, null);
        if (await AllowedAsync(input.Url, ct) is not { } url) return new(WebhookOutcome.UrlNotAllowed, default, null);
        var id = Guid.NewGuid();
        return await SecretAsync(actor, id, (secretId, secret) => store.CreateAsync(actor,
            new(id, url, input.Types, input.IncludeRecipient, secretId, secret), ct));
    }

    public async Task<WebhookOutcome> UpdateAsync(MembershipActor actor, Guid id, WebhookInput input, long expectedVersion,
        CancellationToken ct)
    {
        if (!ValidTypes(input.Types)) return WebhookOutcome.Invalid;
        if (await AllowedAsync(input.Url, ct) is not { } url) return WebhookOutcome.UrlNotAllowed;
        return await store.UpdateAsync(actor, id, url, input.Types, input.IncludeRecipient, expectedVersion, ct);
    }

    public Task<WebhookOutcome> SetEnabledAsync(MembershipActor actor, Guid id, bool enabled, long expectedVersion,
        CancellationToken ct) => store.SetEnabledAsync(actor, id, enabled, expectedVersion, ct);

    public Task<WebhookOutcome> DeleteAsync(MembershipActor actor, Guid id, long expectedVersion, CancellationToken ct) =>
        store.DeleteAsync(actor, id, expectedVersion, ct);

    public Task<WebhookOutcome> TestAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        store.TestAsync(actor, id, Guid.NewGuid(), ct);

    public async Task<WebhookSecretResult> RotateAsync(MembershipActor actor, Guid id, int overlapHours, long expectedVersion,
        CancellationToken ct) => overlapHours is < 0 or > MaximumOverlapHours
        ? new(WebhookOutcome.Invalid, id, null)
        : await SecretAsync(actor, id,
            (secretId, secret) => store.RotateAsync(actor, id, secretId, secret, overlapHours, expectedVersion, ct));

    public Task<WebhookOutcome> RedeliverAsync(MembershipActor actor, Guid id, Guid deliveryId, CancellationToken ct) =>
        store.RedeliverAsync(actor, id, deliveryId, ct);

    public async Task<(WebhookOutcome Outcome, int Queued)> ReplayAsync(MembershipActor actor, Guid id, DateTimeOffset from,
        DateTimeOffset to, IReadOnlyList<string>? types, CancellationToken ct) =>
        from >= to || !ValidTypes(types)
            ? (WebhookOutcome.Invalid, 0)
            : await store.ReplayAsync(actor, id, from, to, types, Guid.NewGuid(), ct);

    private static bool ValidTypes(IReadOnlyList<string>? types) => types is null || types.Count > 0 &&
        types.All(x => MailEventTypes.Parse(x) is not null) && types.Distinct(StringComparer.Ordinal).Count() == types.Count;

    // Advisory: every attempt resolves and checks again. A name without an address yet is accepted, the test tells.
    private async Task<string?> AllowedAsync(string? text, CancellationToken ct)
    {
        if (WebhookUrlRules.Parse(text, rules.Lab, rules.Lab) is not { } url || rules.Refused?.Name(url.IdnHost) == true)
            return null;
        var addresses = await resolver.ResolveAsync(url.IdnHost, ct);
        if (!rules.Lab && !addresses.All(PublicAddressPolicy.IsPublic)) return null;
        if (rules.Refused is { } refused && await refused.AnyAsync(addresses, ct)) return null;
        return url.AbsoluteUri;
    }

    private async Task<WebhookSecretResult> SecretAsync(MembershipActor actor, Guid id,
        Func<Guid, ProtectedWebhookSecret, Task<WebhookOutcome>> save)
    {
        var secretId = Guid.NewGuid();
        var secret = RandomNumberGenerator.GetBytes(WebhookSignature.SecretBytes);
        try
        {
            var outcome = await save(secretId, protector.Protect(new(actor.TenantId, id, secretId), secret));
            return new(outcome, id, outcome == WebhookOutcome.Done ? WebhookSignature.SecretText(secret) : null);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
