namespace Rystem.CommunicationServices.Business.Mail;

public enum ContentScanOutcome { Unavailable = 0, Clean = 1, Infected = 2 }

/// <summary>The malware scanner port (001). Under the "required" policy anything but Clean refuses the content:
/// Unavailable is temporary, Infected is final. No signature name leaves the adapter.</summary>
public interface IContentScanner
{
    Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct);

    /// <summary>Whether the scanner answers at all, for readiness.</summary>
    Task<bool> PingAsync(CancellationToken ct);
}
