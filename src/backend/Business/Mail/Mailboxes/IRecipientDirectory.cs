namespace Rystem.CommunicationServices.Business.Mail.Mailboxes;

public enum RecipientStatus { Accepted, NotHosted, Unknown, Disabled, OverQuota, Temporary }

/// <param name="Mailboxes">Every mailbox the address delivers to; empty unless accepted or over quota.</param>
public sealed record RecipientResolution(RecipientStatus Status, Guid TenantId, IReadOnlyList<Guid> Mailboxes);

/// <summary>Who receives at an address (008-FR-004, consumed by 004 and 009): exact mailbox, exact alias, the base of a
/// "+" tag, then the catch-all.</summary>
public interface IRecipientDirectory
{
    Task<RecipientResolution> ResolveAsync(string address, CancellationToken ct);
}
