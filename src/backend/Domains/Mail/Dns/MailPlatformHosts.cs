namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>Operator settings behind the records. SpfInclude is the host that lists the platform relay's senders.</summary>
public sealed record MailPlatformHosts(string? SpfInclude = null);
