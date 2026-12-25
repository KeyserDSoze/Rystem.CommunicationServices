using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <param name="NextAfter">The sequence to continue after, or null when nothing more is known yet.</param>
public sealed record MailEventPage(IReadOnlyList<MailEvent> Events, int? NextAfter);

/// <summary>The events of one message as its organization's administrator sees them (003 contracts). Events are
/// kept for 30 days; only a current administrator sees any.</summary>
public interface IMailEventReader
{
    Task<IReadOnlyList<MailEvent>> ReadAsync(MembershipActor actor, Guid messageId, CancellationToken ct);
}
