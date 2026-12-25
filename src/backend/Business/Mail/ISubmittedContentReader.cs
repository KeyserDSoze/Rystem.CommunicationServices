namespace Rystem.CommunicationServices.Business.Mail;

/// <param name="Mime">The stored message, when it could be read and is unchanged.</param>
/// <param name="Failure">Why it could not be; the unit waits, so that a host with the wrong storage loses no mail.</param>
public sealed record SubmittedContent(byte[]? Mime, string Failure = "content_unavailable")
{
    public override string ToString() => "SubmittedContent [redacted]";
}

/// <summary>The message of a claimed unit that was submitted by a mail client: the outbox holds only its reference.</summary>
public interface ISubmittedContentReader
{
    Task<SubmittedContent> ReadAsync(DeliveryReference reference, CancellationToken ct);
}
