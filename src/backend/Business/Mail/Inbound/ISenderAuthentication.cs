using System.Net;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Auth;

namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <summary>What could be established about who wrote a received message.</summary>
/// <param name="FromDomain">Null unless there is exactly one From field with one address (004-FR-016).</param>
/// <param name="SpfDomain">The domain the SPF verdict is about.</param>
/// <param name="DkimDomains">The domains of the signatures that verified.</param>
/// <param name="Requested">What the From domain asks for a message that fails DMARC.</param>
/// <param name="TemporaryError">DNS failed where an answer could change a refusal: the sender tries again.</param>
public sealed record SenderVerdicts(string? FromDomain, string? FromAddress, SpfVerdict Spf, string? SpfDomain,
    IReadOnlyList<string> DkimDomains, bool DkimFailed, DmarcOutcome Dmarc, DmarcPolicy Requested, bool TemporaryError,
    bool RiskyAttachment, bool NoReverseDns)
{
    public override string ToString() => "SenderVerdicts [redacted]";
}

/// <summary>SPF, DKIM and DMARC of one received message (004-FR-015). No content leaves it.</summary>
public interface ISenderAuthentication
{
    /// <param name="message">Readable and seekable, as received.</param>
    Task<SenderVerdicts> VerifyAsync(Stream message, IPAddress client, string greeting, string sender, CancellationToken ct);
}
