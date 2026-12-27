using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>The states of 002-FR-015 as administrators filter them. A lease or a handoff in progress is "sending".</summary>
public static class MessageStates
{
    public static readonly string[] All = ["pending", "sending", "accepted_by_transport", "failed", "uncertain"];
}

/// <param name="Address">Null once the content has been removed by retention.</param>
public sealed record MessageRecipient(string? Address, string Kind,
    string State, int? ReplyCode, string? EnhancedStatus, DateTimeOffset UpdatedAt, string? Bounce, string? Tls = null)
{
    public override string ToString() => "MessageRecipient [redacted]";
}

public sealed record MessageDelivery(string Transport, string State, int Attempts, DateTimeOffset? NextAttemptAt,
    DateTimeOffset ExpiresAt, string? Reason, int? ReplyCode, string? EnhancedStatus, DateTimeOffset? CompletedAt,
    string? Tls = null);

/// <summary>A message as its organization sees it: never a body. Subject and addresses only while retained.</summary>
public sealed record MessageView(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, string Origin, string State,
    string? Failure, Guid SenderId, string From, string? Subject, bool Retained,
    IReadOnlyList<MessageRecipient> Recipients, IReadOnlyList<MessageDelivery> Deliveries)
{
    /// <summary>Only in the detail of one message: oldest first, kept for 30 days.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MessageEvent>? Events { get; init; }

    public Guid ServiceId { get; init; }

    public override string ToString() => "MessageView [redacted]";
}

public sealed record MessageEvent(int Sequence, string Type, DateTimeOffset OccurredAt, int? RecipientIndex,
    string? Transport, int? Attempt, int? SmtpCode, string? EnhancedStatus, string? Reason);

/// <param name="Next">The message to continue after, or null on the last page.</param>
public sealed record MessagePage(IReadOnlyList<MessageView> Items, Guid? Next);

public sealed record MessageFilter(string? State, Guid? SenderId, DateTimeOffset? From, DateTimeOffset? To, Guid? After, int Limit,
    Guid? ServiceId = null);

/// <summary>Messages of one organization, newest first. Only its current administrator sees anything.</summary>
public interface IMessageQueryStore
{
    Task<MessagePage> ListAsync(MembershipActor actor, MessageFilter filter, CancellationToken ct);
    Task<MessageView?> ReadAsync(MembershipActor actor, Guid messageId, CancellationToken ct);
}
