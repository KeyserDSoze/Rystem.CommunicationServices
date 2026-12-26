using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rystem.CommunicationServices.Domains.Marketplace;

namespace Rystem.CommunicationServices.Business.Marketplace;

public sealed record WebhookSettings(string KeyHeader, string Key, string SigningSecret)
{
    public override string ToString() => "WebhookSettings [redacted]";
}

public sealed record WebhookHeaders(string? Signature, string? EventId, string? EventType, string? IdempotencyKey);

public enum WebhookOutcome { Accepted, Refused, Invalid }

/// <summary>Takes in the hub's webhooks: the signature over the exact bytes first, then what they say (013-AC-03 to
/// AC-08). Nothing here calls the hub: the answer goes out before the purchase is confirmed.</summary>
public sealed partial class MarketplaceWebhookService(IMarketplaceWebhookStore store, WebhookSettings settings,
    TimeProvider clock)
{
    /// <summary>The hub cannot confirm before it has recorded this answer.</summary>
    public static readonly TimeSpan ConfirmDelay = TimeSpan.FromSeconds(2);

    public bool KeyMatches(string? key) => WebhookSignature.SameKey(settings.Key, key);

    public async Task<WebhookOutcome> ReceiveAsync(WebhookHeaders headers, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (!WebhookSignature.Verify(settings.SigningSecret, headers.Signature, headers.EventId, headers.EventType,
                body.Span, clock.GetUtcNow()))
            return WebhookOutcome.Refused;
        var type = headers.EventType!;
        // The hub's test and events of a newer hub are acknowledged and change nothing.
        if (!MarketplaceEventTypes.IsKnown(type)) return WebhookOutcome.Accepted;
        if (headers.EventId is not { Length: <= 200 } eventId ||
            (headers.IdempotencyKey is { Length: > 0 } sent ? sent : eventId) is not { Length: <= 400 } key ||
            Read(body, key, eventId, type) is not { } notification)
            return WebhookOutcome.Invalid;

        var provisions = MarketplaceEventTypes.Provisions(type);
        var organization = provisions && notification.Buyer is { } buyer
            ? new NewOrganization(Guid.NewGuid(), Guid.NewGuid(),
                CustomerNames.Organization(notification.Details.CustomerName, notification.Details.CustomerEmail ?? buyer.Email),
                CustomerNames.Username(buyer.Email), buyer)
            : null;
        await store.ApplyAsync(notification, MarketplaceEventTypes.Change(type), organization,
            provisions && notification.Buyer is null, ConfirmDelay, ct);
        return WebhookOutcome.Accepted;
    }

    // Two shapes: the context at the root, or inside an envelope. Unknown properties are ignored.
    private MarketplaceNotification? Read(ReadOnlyMemory<byte> body, string key, string eventId, string type)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var context = Object(root, "context") ?? root;
            if (Object(context, "marketplace") is not { } marketplace ||
                Text(marketplace, "subscriptionId", 128) is not { } subscription || !SubscriptionId().IsMatch(subscription))
                return null;
            var term = Object(marketplace, "term");
            var customer = Object(context, "customer");
            var details = new SubscriptionDetails(Text(marketplace, "offerId", 200), Text(marketplace, "planId", 200),
                marketplace.TryGetProperty("quantity", out var quantity) && quantity.ValueKind == JsonValueKind.Number &&
                    quantity.TryGetInt32(out var seats) && seats >= 0 ? seats : null,
                Flag(marketplace, "isTest"), Flag(marketplace, "isFreeTrial"),
                term is { } t ? Time(t, "startDate") : null, term is { } e ? Time(e, "endDate") : null,
                Object(context, "tenant") is { } tenant ? Text(tenant, "tenantName", 200) : null,
                customer is { } c ? Text(c, "email", 320) : null);
            Buyer? buyer = null;
            if (Object(context, "activatedBy") is { } activated &&
                Guid.TryParse(Text(activated, "tenantId", 64), out var directory) && directory != Guid.Empty &&
                Guid.TryParse(Text(activated, "objectId", 64), out var person) && person != Guid.Empty)
                buyer = new(directory, person, Text(activated, "email", 320));
            var occurred = Time(root, "occurredAt") ?? Time(context, "generatedAt") ?? clock.GetUtcNow();
            return new(key, eventId, type, subscription, occurred, details, buyer);
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Object(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? Text(JsonElement parent, string name, int limit) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text && text.Length <= limit && !text.Any(char.IsControl) ? text : null;

    private static bool? Flag(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static DateTimeOffset? Time(JsonElement parent, string name) =>
        Text(parent, name, 64) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) && time.Year is >= 2000 and <= 2200 ? time.ToUniversalTime() : null;

    // Not "." or "..", which would change the address of the hub call they are part of.
    [GeneratedRegex(@"\A(?!\.\.?\z)[A-Za-z0-9._:-]{1,128}\z")]
    private static partial Regex SubscriptionId();
}
