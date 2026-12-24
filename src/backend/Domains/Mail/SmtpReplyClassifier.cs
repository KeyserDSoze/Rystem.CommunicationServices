using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Domains.Mail;

public static partial class SmtpReplyClassifier
{
    /// <returns>Null for a reply that neither accepts nor refuses.</returns>
    public static RecipientState? Classify(int code) => code switch
    {
        >= 200 and < 300 => RecipientState.Accepted,
        >= 400 and < 500 => RecipientState.Deferred,
        >= 500 and < 600 => RecipientState.Rejected,
        _ => null
    };

    /// <summary>The RFC 3463 code at the start of a reply. The reply text itself is never kept.</summary>
    public static string? EnhancedStatus(string? reply) =>
        reply is not null && Enhanced().Match(reply) is { Success: true } match ? match.Value : null;

    [GeneratedRegex(@"^[245]\.[0-9]{1,3}\.[0-9]{1,3}(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex Enhanced();
}
