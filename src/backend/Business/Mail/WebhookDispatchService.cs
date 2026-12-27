using System.Security.Cryptography;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public enum WebhookAttemptResult { Succeeded, Retrying, Failed, Disabled, Postponed, LeaseLost }

/// <summary>Sends what is due, signed, and records the answer (003-FR-010, FR-012, FR-013). A process that stops
/// after sending leaves a lease to run out, and the same event is sent again: receivers deduplicate by its ID.</summary>
/// <param name="sample">A uniform value from 0 to 1 for the jitter.</param>
public sealed class WebhookDispatchService(IWebhookDeliveryStore store, IWebhookSender sender, IWebhookSecretProtector protector,
    TimeProvider clock, Func<double>? sample = null)
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    /// <summary>How long a delivery waits when its secret cannot be read with the configured key.</summary>
    public static readonly TimeSpan KeyUnavailable = TimeSpan.FromMinutes(5);

    public Task<IReadOnlyList<ClaimedWebhook>> ClaimAsync(int limit, CancellationToken ct) => store.ClaimAsync(Lease, limit, ct);

    public async Task<WebhookAttemptResult> DeliverAsync(ClaimedWebhook claimed, CancellationToken ct)
    {
        var keys = new List<byte[]>(WebhookSignature.MaximumSecrets);
        try
        {
            try
            {
                foreach (var secret in claimed.Secrets)
                    keys.Add(protector.Unprotect(new(claimed.TenantId, claimed.EndpointId, secret.SecretId), secret.Value));
            }
            catch (CryptographicException)
            {
                await store.PostponeAsync(claimed, KeyUnavailable, ct);
                return WebhookAttemptResult.Postponed;
            }
            var body = claimed.Event is { } mail
                ? mail.ToUtf8Json(claimed.Recipient)
                : WebhookTestPayload.ToUtf8Json(claimed.EventId, claimed.OccurredAt, claimed.TenantId);
            var id = MailEvent.Identifier(claimed.EventId);
            var timestamp = clock.GetUtcNow().ToUnixTimeSeconds();
            var result = await sender.SendAsync(
                new(claimed.Url, id, timestamp, WebhookSignature.Header(keys, id, timestamp, body), body), ct);
            // A test is something somebody is waiting for: it is tried once.
            var next = result.Succeeded || claimed.Type == WebhookTestPayload.Type ? null
                : WebhookRetrySchedule.Delay(claimed.Attempt, sample?.Invoke() ?? Random.Shared.NextDouble(), result.RetryAfter);
            var recorded = await store.CompleteAsync(claimed, result.StatusCode, result.Duration, result.Failure, next, ct);
            return recorded switch
            {
                WebhookRecorded.LeaseLost => WebhookAttemptResult.LeaseLost,
                WebhookRecorded.EndpointDisabled => WebhookAttemptResult.Disabled,
                _ => result.Succeeded ? WebhookAttemptResult.Succeeded
                    : next is null ? WebhookAttemptResult.Failed : WebhookAttemptResult.Retrying
            };
        }
        finally
        {
            foreach (var key in keys) CryptographicOperations.ZeroMemory(key);
        }
    }
}
