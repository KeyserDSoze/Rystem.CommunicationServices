namespace Rystem.CommunicationServices.Business.Email;

public enum SendingRefusalReason { Paused, Limit, TooManyRecipients }

/// <summary>Why the organization's sending limits or pause refused a whole message (015).</summary>
/// <param name="Limit">The recipients allowed in the window, or in one message.</param>
/// <param name="Window">"hour" or "day" for an exhausted allowance.</param>
public sealed record SendingRefusal(SendingRefusalReason Reason, int Limit = 0, string? Window = null,
    int RetryAfterSeconds = 0);
