using System.Net;
using Rystem.CommunicationServices.Domains.Mail.Smtp;

namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <param name="ClientAddress">The peer, or the address a trusted proxy reported.</param>
/// <param name="ClientName">What the client called itself. Untrusted.</param>
/// <param name="Sender">The envelope sender as received; empty for the null sender.</param>
/// <param name="DeclaredSize">The SIZE given with MAIL.</param>
public sealed record InboundEnvelope(string SessionId, IPAddress ClientAddress, string ClientName, bool Secured,
    string Sender, long? DeclaredSize = null);

/// <summary>The answer to MAIL, and the transaction when it was accepted.</summary>
public sealed record InboundStart(SmtpReply Reply, IInboundTransaction? Transaction);

/// <summary>What an SMTP listener does with mail (004). The session engine knows the protocol and its limits; who is
/// accepted and what happens to the message is decided here, so that mailbox delivery (008) and submission (009) plug
/// in without another server.</summary>
public interface IInboundMailHandler
{
    Task<InboundStart> BeginAsync(InboundEnvelope envelope, CancellationToken ct);
}

public interface IInboundTransaction
{
    /// <summary>A success reply accepts the recipient; the address is as received.</summary>
    Task<SmtpReply> AddRecipientAsync(string address, CancellationToken ct);

    /// <summary>A success reply means the handler is durably done with the message: it is answered to the sender,
    /// who then forgets it.</summary>
    /// <param name="message">The data as received, dot-unstuffed, readable and seekable only during the call.</param>
    Task<SmtpReply> AcceptAsync(Stream message, CancellationToken ct);
}
