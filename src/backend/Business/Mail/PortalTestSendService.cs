using System.Globalization;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Mail;

public enum TestSendStatus
{
    Enqueued, Forbidden, RecipientInvalid, SenderNotReady, TransportNotConfigured, RecipientSuppressed, SendingOnHold,
    LimitReached, Throttled, CapacityExceeded, SenderDomainNotReady, SubscriptionInactive, ServiceArchived,
    SendingRefused
}

public sealed record TestSendResult(TestSendStatus Status, Guid? MessageId = null, TimeSpan? RetryAfter = null,
    SendingRefusal? Refusal = null);

public sealed record TestSender(TestSendStatus Status, string? Address = null)
{
    public override string ToString() => "TestSender [redacted]";
}

public interface IPortalTestSendStore
{
    /// <returns>Enqueued with the address when the sender may send now; otherwise why not.</returns>
    Task<TestSender> SenderAsync(MembershipActor actor, Guid senderId, CancellationToken ct);
    /// <summary>Checks the administrator, organization, sender, transport, suppression, quota and test limit again, atomically.</summary>
    Task<TestSendResult> EnqueueAsync(MembershipActor actor, EmailSubmission submission, CancellationToken ct);
}

/// <summary>
/// A test from the portal (002-FR-046): one recipient and server-written content, stored like API mail and marked as a
/// test. The same worker signs, checks and delivers it.
/// </summary>
public sealed class PortalTestSendService(IPortalTestSendStore store, DomainAdmissionPolicy policy, TimeProvider clock)
{
    public const string Subject = "Test message from your email portal";

    public async Task<TestSendResult> SendAsync(MembershipActor actor, Guid senderId, string? recipient, CancellationToken ct)
    {
        var sender = await store.SenderAsync(actor, senderId, ct);
        if (sender.Status != TestSendStatus.Enqueued) return new(sender.Status);
        var address = sender.Address!;
        if (!policy.IsAllowed(address[(address.LastIndexOf('@') + 1)..])) return new(TestSendStatus.SenderNotReady);
        var body = string.Create(CultureInfo.InvariantCulture, $"""
            This is a test message sent from the administration portal.

            Sender: {address}
            Created: {clock.GetUtcNow():yyyy-MM-dd HH:mm} UTC

            If you can read this, the message reached your mailbox. No reply is needed.
            """).ReplaceLineEndings("\n");
        var submission = EmailSubmission.TryCreate(senderId, address, [recipient], Subject, body,
            "portal-test-" + Guid.NewGuid().ToString("N"));
        return submission is null ? new(TestSendStatus.RecipientInvalid) : await store.EnqueueAsync(actor, submission, ct);
    }
}
