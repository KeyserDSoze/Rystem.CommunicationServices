using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Rystem.CommunicationServices.Client;

/// <summary>The request as bytes. The message is read once, when the send is called, so that every attempt sends the
/// same ones whatever the application does with its lists and objects meanwhile.</summary>
internal static class RequestJson
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>The message without its attachments, which are not known before they are uploaded.</summary>
    public static byte[] Message(EmailMessage message)
    {
        var inline = message.Subject is not null || message.TextBody is not null || message.HtmlBody is not null;
        if (message.Template is null == !inline || inline && (message.Subject is null || message.TextBody is null && message.HtmlBody is null))
            throw new ArgumentException("A message has either a subject with a text or HTML body, or a template.", nameof(message));
        ArgumentNullException.ThrowIfNull(message.From, nameof(message));
        ArgumentNullException.ThrowIfNull(message.To, nameof(message));
        var json = new StringBuilder("{");
        Member(json, "senderId", message.SenderId.ToString("D"));
        Member(json, "from", message.From);
        Addresses(json, "recipients", message.To);
        Addresses(json, "cc", message.Cc);
        Addresses(json, "bcc", message.Bcc);
        Addresses(json, "replyTo", message.ReplyTo);
        if (message.Subject is not null) Member(json, "subject", message.Subject);
        if (message.TextBody is not null) Member(json, "textBody", message.TextBody);
        if (message.HtmlBody is not null) Member(json, "htmlBody", message.HtmlBody);
        if (message.Template is { } template)
        {
            Member(json, "templateId", template.Id.ToString("D"));
            if (template.Version is { } version)
                Name(json, "templateVersion").Append(version.ToString(CultureInfo.InvariantCulture));
            if (template.Variables is { } variables)
            {
                Name(json, "variables");
                using var document = JsonDocument.Parse(variables.ToJsonString());
                Value(json, document.RootElement);
            }
        }
        if (message.Unsubscribe is { } unsubscribe)
        {
            Name(json, "unsubscribe").Append('{');
            Member(json, "mode", unsubscribe.IsHosted ? "hosted" : "custom");
            if (unsubscribe.Url is { } url) Member(json, "url", url.AbsoluteUri);
            if (unsubscribe.Mailto is { } mailto) Member(json, "mailto", mailto);
            json.Append('}');
        }
        json.Append('}');
        try { return StrictUtf8.GetBytes(json.ToString()); }
        catch (EncoderFallbackException) { throw new ArgumentException("The message contains text that is not valid Unicode.", nameof(message)); }
    }

    /// <summary>The same bytes naming the uploads of the attachments, in order.</summary>
    public static byte[] WithUploads(byte[] message, IReadOnlyList<Guid> uploads)
    {
        var names = string.Join(",", uploads.Select(x => FormattableString.Invariant($$"""{"uploadId":"{{x:D}}"}""")));
        return [.. message.AsSpan(0, message.Length - 1), .. Encoding.UTF8.GetBytes($$""","attachments":[{{names}}]}""")];
    }

    private static StringBuilder Name(StringBuilder json, string name)
    {
        if (json[^1] != '{') json.Append(',');
        return json.Append('"').Append(name).Append("\":");
    }

    private static void Member(StringBuilder json, string name, string value) => Text(Name(json, name), value);

    private static void Addresses(StringBuilder json, string name, IReadOnlyList<string>? addresses)
    {
        if (addresses is null or { Count: 0 }) return;
        Name(json, name).Append('[');
        foreach (var address in addresses)
        {
            ArgumentNullException.ThrowIfNull(address, name);
            if (json[^1] != '[') json.Append(',');
            Text(json, address);
        }
        json.Append(']');
    }

    // Only what JSON requires is escaped: the service limits the bytes of the request, and escapes would multiply them.
    private static void Text(StringBuilder json, string value)
    {
        json.Append('"');
        foreach (var c in value)
            _ = c switch
            {
                '"' => json.Append("\\\""),
                '\\' => json.Append("\\\\"),
                '\n' => json.Append("\\n"),
                '\r' => json.Append("\\r"),
                '\t' => json.Append("\\t"),
                < ' ' => json.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)),
                _ => json.Append(c)
            };
        json.Append('"');
    }

    private static void Value(StringBuilder json, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                json.Append('{');
                foreach (var property in value.EnumerateObject())
                {
                    if (json[^1] != '{') json.Append(',');
                    Text(json, property.Name);
                    json.Append(':');
                    Value(json, property.Value);
                }
                json.Append('}');
                break;
            case JsonValueKind.Array:
                json.Append('[');
                var first = true;
                foreach (var item in value.EnumerateArray())
                {
                    if (!first) json.Append(',');
                    first = false;
                    Value(json, item);
                }
                json.Append(']');
                break;
            case JsonValueKind.String:
                Text(json, value.GetString()!);
                break;
            default:
                json.Append(value.GetRawText());
                break;
        }
    }
}
