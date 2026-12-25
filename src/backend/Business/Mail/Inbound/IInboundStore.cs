using Rystem.CommunicationServices.Business.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <summary>What an organization asks of the mail it receives (001 scan policy, 004 inbound policy).</summary>
public sealed record InboundPolicy(bool ScanRequired, long MaximumMessageBytes, bool DmarcRejectToJunk,
    IReadOnlyList<string> AllowedSenders, IReadOnlyList<string> BlockedSenders)
{
    public override string ToString() => "InboundPolicy [redacted]";
}

public enum ContentReservation { Reserved, RateLimited, Unavailable }

/// <summary>Where a message goes and what the delivery log keeps about it.</summary>
public sealed record InboundFiling(bool Junk, string Spf, string Dkim, string Dmarc, bool Scanned);

/// <summary>The inbound side of the mailbox store (ADR 0252), for the listener's restricted role.</summary>
public interface IInboundStore : IRecipientDirectory
{
    Task<InboundPolicy> ReadPolicyAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Records the content before its object is written, and counts the organization's rate.</summary>
    Task<ContentReservation> ReserveAsync(Guid tenantId, Guid contentId, CancellationToken ct);

    /// <summary>One transaction: every mailbox of the recipients gets an entry, or none does.</summary>
    /// <param name="message">The bytes of the stored content, seekable.</param>
    /// <returns>False when a recipient can no longer take it: nothing was delivered.</returns>
    Task<bool> DeliverAsync(ContentReference content, IReadOnlyCollection<string> recipients, Stream message,
        InboundFiling filing, CancellationToken ct);
}
