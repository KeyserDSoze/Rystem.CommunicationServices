namespace Rystem.CommunicationServices.Business.Mail;

public enum FeedbackResult { Applied, Ignored, Rejected, Retry }

/// <summary>What comes back about delivered mail (002-FR-033), called by the listener of feature 004. Recognizing
/// recipients, reading reports, correlating them and deciding what they may change happens here, never in the
/// listener.</summary>
public interface IFeedbackReportHandler
{
    /// <summary>Whether mail for this address is taken. It throws when that cannot be decided now.</summary>
    Task<bool> AcceptsRecipientAsync(string address, CancellationToken ct);

    /// <summary>Applied or Ignored only once nothing more is to be recorded.</summary>
    /// <param name="message">The report exactly as received, readable and seekable.</param>
    Task<FeedbackResult> HandleAsync(string recipientAddress, Stream message, CancellationToken ct);
}
