namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>What features 004 and 009 will enable per domain. Their records are not requested until then.</summary>
public sealed record DomainMailCapabilities(bool Inbound = false, bool Submission = false, bool Imap = false,
    bool Autodiscovery = false, bool MtaSts = false, string? InboundHost = null)
{
    public static DomainMailCapabilities None { get; } = new();
}
