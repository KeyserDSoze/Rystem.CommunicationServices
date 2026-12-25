using Rystem.CommunicationServices.Business.Mail.Certificates;

namespace Rystem.CommunicationServices.MailHost.Smtp;

/// <summary>What one SMTP listener offers and how far it lets a client go (004-FR-008, 004-FR-038). The submission
/// listener of 009 is another profile of the same engine.</summary>
public sealed record SmtpProfile(string HostName, CertificateUsage Certificate, long MaximumMessageBytes,
    int MaximumRecipients)
{
    public int MaximumTransactions { get; init; } = 100;
    public int MaximumErrors { get; init; } = 10;
    /// <summary>After this many refused recipients every further reply to RCPT is delayed.</summary>
    public int UnknownRecipientsBeforeDelay { get; init; } = 5;
    public int MaximumUnknownRecipients { get; init; } = 10;
    public TimeSpan UnknownRecipientDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(300);
    public TimeSpan DataTimeout { get; init; } = TimeSpan.FromSeconds(180);
    /// <summary>For the whole of one message, however steadily it arrives.</summary>
    public TimeSpan DataDeadline { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>Greetings, NOOP, RSET, VRFY and HELP since the last message.</summary>
    public int MaximumIdleCommands { get; init; } = 100;
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>A pause before the greeting. A client that talks before it is refused.</summary>
    public TimeSpan GreetingDelay { get; init; }
    public int MemoryBufferBytes { get; init; } = 1024 * 1024;
    public string BufferDirectory { get; init; } = Path.GetTempPath();
}
