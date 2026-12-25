namespace Rystem.CommunicationServices.Business.Mail.Mailboxes;

public interface IMailboxSubscription : IDisposable
{
    /// <summary>Completes at the first change after <see cref="Reset"/>.</summary>
    Task Changed { get; }
    void Reset();
}

/// <summary>Tells sessions that a mailbox changed, on any node (009-FR-016). A notification can be lost: whoever waits
/// also looks by itself now and then.</summary>
public interface IMailboxNotifications
{
    IMailboxSubscription Subscribe(Guid mailboxId);
}
