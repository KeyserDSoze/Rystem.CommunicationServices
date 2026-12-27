namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>What the operator may write about a pause or a release (015).</summary>
public static class SendingRules
{
    public const int MaximumReason = 500;

    /// <summary>One line of text. The reason of a pause is shown to the customer.</summary>
    public static bool IsReason(string? reason) =>
        !string.IsNullOrWhiteSpace(reason) && reason.Length <= MaximumReason && !reason.Any(char.IsControl);
}
