namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Why an attempt did not succeed; the only words kept about an answer (003-FR-022).</summary>
public enum WebhookFailure { Url, Dns, Address, Connect, Tls, Timeout, Response, Status }

/// <summary>One signed attempt. Nothing of it is logged.</summary>
public sealed record WebhookRequest(string Url, string Id, long Timestamp, string Signature, byte[] Body)
{
    public override string ToString() => "WebhookRequest [redacted]";
}

/// <param name="RetryAfter">How long a 429 or 503 asked to wait.</param>
public sealed record WebhookSendResult(int? StatusCode, WebhookFailure? Failure, TimeSpan? RetryAfter, TimeSpan Duration)
{
    public bool Succeeded => Failure is null;
}

/// <summary>Sends to a customer's URL without reaching anything that is not public (003-FR-018).</summary>
public interface IWebhookSender
{
    Task<WebhookSendResult> SendAsync(WebhookRequest request, CancellationToken ct);
}
