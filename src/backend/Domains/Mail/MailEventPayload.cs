using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>One change of a message or of one of its recipients. It has no member for an address, a subject, a body
/// or anything a peer wrote as text (003-FR-005).</summary>
public sealed partial record MailEvent(Guid Id, MailEventType Type, DateTimeOffset OccurredAt, Guid TenantId,
    Guid MessageId, int Sequence, int? RecipientIndex, TransportKind? Transport, int? Attempt, int? SmtpCode,
    string? EnhancedStatus, string? Reason)
{
    public const int MaximumBytes = 8192;
    public string EventId => "evt_" + Id.ToString("N");
    public override string ToString() => "MailEvent [redacted]";

    /// <summary>The published payload, with a fixed member order so that the same event is always the same bytes.
    /// A message event has no recipient members.</summary>
    public byte[] ToUtf8Json()
    {
        if (!Enum.IsDefined(Type) || SmtpCode is < 200 or > 599 || Reason is not null && !MailEventTypes.Reasons.Contains(Reason)
            || EnhancedStatus is not null && !Enhanced().IsMatch(EnhancedStatus))
            throw new InvalidOperationException("Unsupported mail event value.");
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("specVersion", "1");
            json.WriteString("id", EventId);
            json.WriteString("type", MailEventTypes.Name(Type));
            json.WriteString("occurredAt",
                OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF'Z'", CultureInfo.InvariantCulture));
            json.WriteString("tenantId", TenantId);
            json.WriteStartObject("data");
            json.WriteString("messageId", MessageId);
            json.WriteNumber("sequence", Sequence);
            if (RecipientIndex is { } index) json.WriteNumber("recipientIndex", index);
            if (Transport is { } transport) json.WriteString("transport", TransportKinds.Name(transport));
            else json.WriteNull("transport");
            if (RecipientIndex is not null)
            {
                Number("attempt", Attempt);
                Number("smtpCode", SmtpCode);
                json.WriteString("enhancedStatus", EnhancedStatus);
                json.WriteString("reason", Reason);
            }
            json.WriteBoolean("final", MailEventTypes.IsFinal(Type));
            json.WriteEndObject();
            json.WriteEndObject();

            void Number(string name, int? value)
            {
                if (value is { } number) json.WriteNumber(name, number);
                else json.WriteNull(name);
            }
        }
        return buffer.Length <= MaximumBytes ? buffer.ToArray()
            : throw new InvalidOperationException("Mail event payload is too large.");
    }

    [GeneratedRegex(@"^[245]\.[0-9]{1,3}\.[0-9]{1,3}\z")]
    private static partial Regex Enhanced();
}
