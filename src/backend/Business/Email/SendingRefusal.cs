namespace Rystem.CommunicationServices.Business.Email;

public enum SendingRefusalReason { Paused, Limit, TooManyRecipients }

/// <summary>Why the organization's sending limits or pause refused a whole message (015).</summary>
/// <param name="Limit">The recipients allowed in the window, or in one message.</param>
/// <param name="Window">"hour" or "day" for an exhausted allowance.</param>
public sealed record SendingRefusal(SendingRefusalReason Reason, int Limit = 0, string? Window = null,
    int RetryAfterSeconds = 0);

/// <summary>Asked before a message is judged: whether the organization may send it now, so that one that may not
/// does not load the content filter, and the name the sender has (015). Acceptance checks both again.</summary>
public sealed record SendingPrecheck(string? SenderName, SendingRefusal? Refusal = null);
