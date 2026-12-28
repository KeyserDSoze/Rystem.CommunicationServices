namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>The event catalog of specification 003 (003-FR-003).</summary>
public enum MailEventType { Accepted = 1, Relayed, Delivered, Deferred, Bounced, Failed, Uncertain, Complained }

public static class MailEventTypes
{
    public static IReadOnlyList<string> Reasons { get; } = ["mailbox_unknown", "rejected", "domain_invalid", "null_mx",
        "message_too_large", "temporary", "throttled", "dns_unavailable", "connection_failed", "tls_policy", "expired",
        "authorization_denied", "recipient_suppressed", "transport_unavailable", "handoff_unknown", "complaint",
        "attachment_rejected"];

    public static string Name(MailEventType type) => "email." + type.ToString().ToLowerInvariant();

    public static MailEventType? Parse(string? name)
    {
        foreach (var type in Enum.GetValues<MailEventType>())
            if (Name(type) == name) return type;
        return null;
    }

    /// <summary>No later event about the same recipient changes the outcome.</summary>
    public static bool IsFinal(MailEventType type) =>
        type is MailEventType.Bounced or MailEventType.Failed or MailEventType.Complained;
}
