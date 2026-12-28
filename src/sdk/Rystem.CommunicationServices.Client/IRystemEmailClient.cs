namespace Rystem.CommunicationServices.Client;

/// <summary>Sends email and follows it through the public API of Rystem Communication Services. Thread safe.</summary>
public interface IRystemEmailClient
{
    /// <summary>Submits a message. Success means the service accepted it for delivery, not that it was delivered.
    /// Temporary failures are retried with the same idempotency key and the same bytes. The client never sends a message
    /// again because of its status.</summary>
    /// <exception cref="ArgumentException">The message cannot be sent as it is; nothing was sent.</exception>
    /// <exception cref="RystemApiException">The service refused it, or could not be reached.</exception>
    /// <exception cref="RystemOperationCanceledException">The token was cancelled.</exception>
    Task<SendReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default);

    /// <summary>The status of a message sent with this API key. An unknown one is a 404
    /// <see cref="RystemApiException"/>.</summary>
    Task<MessageStatus> GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>What happened to a message, oldest first. Events are kept for 30 days.</summary>
    /// <param name="messageId">The message.</param>
    /// <param name="after">Only events with a greater sequence.</param>
    /// <param name="limit">1 to 100.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<EmailEventPage> GetEventsAsync(Guid messageId, int after = 0, int limit = 100,
        CancellationToken cancellationToken = default);
}
