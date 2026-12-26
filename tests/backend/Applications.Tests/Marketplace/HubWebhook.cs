using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>Builds webhooks exactly as the hub sends them (docs/marketplace-saas-integration.md, section 3): both body
/// shapes, the four headers and the signature over time, event ID, type and body.</summary>
public sealed class HubWebhook
{
    public const string Key = "hub-webhook-key-0123456789abcdef", Secret = "hub-signing-secret-0123456789abcdef";

    public required string Type { get; init; }
    public required string Body { get; set; }
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public string IdempotencyKey { get; set; } = "internal:" + Guid.NewGuid().ToString("N");
    public string ApiKey { get; set; } = Key;
    public string SigningSecret { get; set; } = Secret;
    public DateTimeOffset SignedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? SignatureHeader { get; set; }

    public HttpRequestMessage Request(string path = "/api/marketplace/webhook")
    {
        var seconds = SignedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningSecret),
            Encoding.UTF8.GetBytes($"{seconds}.{EventId}.{Type}.{Body}"));
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-API-Key", ApiKey);
        request.Headers.TryAddWithoutValidation("X-Agic-Signature",
            SignatureHeader ?? $"t={seconds},v1={Convert.ToHexString(hash).ToLowerInvariant()}");
        request.Headers.TryAddWithoutValidation("X-Agic-Event-Id", EventId);
        request.Headers.TryAddWithoutValidation("X-Agic-Event-Type", Type);
        request.Headers.TryAddWithoutValidation("X-Agic-Idempotency-Key", IdempotencyKey);
        return request;
    }

    private static object Marketplace(string subscription, string plan) => new
    {
        subscriptionId = subscription, offerId = "mail-offer", planId = plan, quantity = 1,
        status = "PendingFulfillmentStart", isTest = false, isFreeTrial = false,
        term = new { startDate = (string?)null, endDate = (string?)null }
    };

    /// <summary>The context at the root: landing.submitted and the activation that follows a confirm.</summary>
    public static HubWebhook Landing(string subscription, Guid? buyerTenant, Guid? buyer, string tenantName = "Contoso",
        string type = "landing.submitted", DateTimeOffset? at = null)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schemaVersion"] = "1.1", ["submissionId"] = Guid.NewGuid(), ["status"] = "deploying",
            ["generatedAt"] = (at ?? DateTimeOffset.UtcNow).ToString("O"),
            ["activatedBy"] = buyer is null ? null : new { objectId = buyer, tenantId = buyerTenant, email = "Jane.Doe@contoso.test" },
            ["tenant"] = new { tenantId = buyerTenant, tenantName },
            ["customer"] = new { tenantId = buyerTenant, tenantName, email = "billing@contoso.test" },
            ["marketplace"] = Marketplace(subscription, "business"),
            ["form"] = new { values = new { } },
            ["urls"] = new { confirm = "https://hub.invalid/confirm" }
        });
        return new() { Type = type, Body = body };
    }

    /// <summary>The envelope of every other event.</summary>
    public static HubWebhook Event(string type, string subscription, DateTimeOffset? at = null, string plan = "business")
    {
        var id = Guid.NewGuid().ToString();
        var key = "internal:" + subscription + ":" + type + ":" + Guid.NewGuid().ToString("N");
        var body = JsonSerializer.Serialize(new
        {
            schemaVersion = "1.0", eventId = id, eventType = type,
            occurredAt = (at ?? DateTimeOffset.UtcNow).ToString("O"), idempotencyKey = key,
            context = new
            {
                marketplace = Marketplace(subscription, plan), tenant = new { tenantName = "Contoso" },
                customer = new { email = "billing@contoso.test" }
            }
        });
        return new() { Type = type, Body = body, EventId = id, IdempotencyKey = key };
    }
}
