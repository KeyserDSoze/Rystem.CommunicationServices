using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The listener faces the Internet. Its role (PostgresMx) must be able to run exactly these functions and to
/// read no table (004-FR-033); a role that can do more stops the process.</summary>
public static class PostgresMxRoleGuard
{
    private static readonly string[] FeedbackOnly =
    [
        "rystem_feedback_accepts()/1", "rystem_feedback_record()/5", "rystem_feedback_complaint_policy()/0",
        "rystem_feedback_complaint()/7"
    ];

    // Mx:Mode Full adds what delivering to a mailbox needs (deploy/database/optional/mx_mailboxes.sql).
    private static readonly string[] Full =
    [
        .. FeedbackOnly, "rystem_mail_resolve()/1", "rystem_mail_policy()/1", "rystem_mail_reserve()/2", "rystem_mail_deliver()/7"
    ];

    public static Task ValidateAsync(NpgsqlDataSource source, bool inbound, CancellationToken ct) =>
        PostgresMailRoleGuard.ValidateAsync(source, inbound ? Full : FeedbackOnly, inbound
            ? "The MX role requires only the feedback and inbound mail functions (Mx:Mode Full) and no table privileges."
            : "The MX role requires only the four feedback functions and no table privileges.", ct);
}
