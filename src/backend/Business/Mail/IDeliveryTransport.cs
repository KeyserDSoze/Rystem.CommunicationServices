using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>A relay saved in the portal, with its password for the length of one attempt.</summary>
public sealed record RelayEndpoint(string Host, int Port, RelayTlsMode Tls, string Username,
    [property: JsonIgnore] string Password, bool AllowPrivate)
{
    public override string ToString() => "RelayEndpoint [redacted]";
}

/// <param name="Relay">Null for the deployment's own relay, and for direct delivery.</param>
/// <param name="Recipients">Envelope recipients still waiting for a result; the headers keep all of them.</param>
public sealed record DeliveryRequest([property: JsonIgnore] OutboundEmail Email, RelayEndpoint? Relay,
    [property: JsonIgnore] IReadOnlyList<string> Recipients, DirectRoute? Direct = null, string? ReturnPathLabel = null)
{
    public override string ToString() => "DeliveryRequest [redacted]";
}

/// <summary>Answer of the durable handoff fence: the recipients that may still be offered.</summary>
public sealed record HandoffGrant(Guid FeedbackToken, [property: JsonIgnore] IReadOnlyList<string> Recipients)
{
    public override string ToString() => "HandoffGrant [redacted]";
}

public sealed record RecipientOutcome([property: JsonIgnore] string Address, RecipientState State, int? Code = null,
    string? EnhancedStatus = null)
{
    public override string ToString() => "RecipientOutcome [redacted]";
}

/// <param name="HandedOff">Whether the fence was passed, so that a message may have left.</param>
/// <param name="Reason">A fixed code, never text from the peer.</param>
/// <param name="Tls">Direct delivery only: how the session that answered was protected.</param>
/// <param name="Throttled">Direct delivery only: the destination asked to slow down.</param>
public sealed record DeliveryResult(bool HandedOff, IReadOnlyList<RecipientOutcome> Recipients, string? Reason = null,
    TlsLevel? Tls = null, bool Throttled = false);

/// <summary>
/// One attempt over one SMTP session. The implementation calls <paramref name="beginHandoff"/> after the session is
/// secured and authenticated and before MAIL FROM, and sends only what it grants. An exception from that call is
/// passed to the caller; every other failure is a result, uncertain only when message data may have left.
/// </summary>
public interface IDeliveryTransport
{
    Task<DeliveryResult> DeliverAsync(DeliveryRequest request, Func<CancellationToken, Task<HandoffGrant?>> beginHandoff,
        CancellationToken ct);
}
