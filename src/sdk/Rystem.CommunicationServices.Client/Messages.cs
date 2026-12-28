using System.Text.Json.Nodes;

namespace Rystem.CommunicationServices.Client;

/// <summary>One message to send. It has either inline content (<see cref="Subject"/> with <see cref="TextBody"/>,
/// <see cref="HtmlBody"/> or both) or a <see cref="Template"/>, never both.</summary>
public sealed class EmailMessage
{
    /// <summary>The sender identifier given by the administrator.</summary>
    public required Guid SenderId { get; init; }

    /// <summary>The address of that sender.</summary>
    public required string From { get; init; }

    /// <summary>The To addresses, at least one. To, Cc and Bcc hold at most 20 different addresses together.</summary>
    public required IReadOnlyList<string> To { get; init; }

    /// <summary>The Cc addresses.</summary>
    public IReadOnlyList<string>? Cc { get; init; }

    /// <summary>The Bcc addresses. They are written to no header.</summary>
    public IReadOnlyList<string>? Bcc { get; init; }

    /// <summary>Up to 5 Reply-To mailboxes. They need not be senders and are not recipients.</summary>
    public IReadOnlyList<string>? ReplyTo { get; init; }

    /// <summary>The subject of inline content, at most 200 UTF-8 bytes.</summary>
    public string? Subject { get; init; }

    /// <summary>The plain text body, at most 32 KiB of UTF-8. The service does not derive it from the HTML.</summary>
    public string? TextBody { get; init; }

    /// <summary>The HTML body, at most 32 KiB of UTF-8.</summary>
    public string? HtmlBody { get; init; }

    /// <summary>A published template instead of subject and bodies.</summary>
    public EmailTemplate? Template { get; init; }

    /// <summary>Up to 20 files, in the order the message carries them. The client uploads them and then sends the
    /// message; the organization decides how many and how large they may be.</summary>
    public IReadOnlyList<EmailAttachment>? Attachments { get; init; }

    /// <summary>The <c>List-Unsubscribe</c> headers, when wanted.</summary>
    public EmailUnsubscribe? Unsubscribe { get; init; }

    /// <summary>1 to 128 letters, digits, <c>.</c>, <c>_</c> or <c>-</c>. Repeating it with the same message returns
    /// the original one. Store it before sending if the send must survive a restart of your application; without one the
    /// client makes a random key for each call. Keys are scoped to the API key and are forgotten when the service
    /// deletes the message, 90 days after it finished.</summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>A published template of the organization and the values it reads.</summary>
/// <param name="id">The template identifier.</param>
public sealed class EmailTemplate(Guid id)
{
    /// <summary>The template identifier.</summary>
    public Guid Id { get; } = id;

    /// <summary>A published version, or null for the current one at first acceptance.</summary>
    public int? Version { get; init; }

    /// <summary>Strings, integers, booleans, null, arrays and objects. The values are not stored by the service and are
    /// as private as the content of a message.</summary>
    public JsonObject? Variables { get; init; }
}

/// <summary>The unsubscribe option of a message (RFC 2369 and RFC 8058).</summary>
public sealed class EmailUnsubscribe
{
    private EmailUnsubscribe(bool hosted, Uri? url, string? mailto) => (IsHosted, Url, Mailto) = (hosted, url, mailto);

    /// <summary>A link served by the service, with one-click unsubscribe. The message has exactly one recipient.</summary>
    public static EmailUnsubscribe Hosted { get; } = new(true, null, null);

    /// <summary>Whether the service issues the link.</summary>
    public bool IsHosted { get; }

    /// <summary>Your own HTTPS address, which must accept the one-click POST.</summary>
    public Uri? Url { get; }

    /// <summary>Your own mailbox, without <c>mailto:</c>.</summary>
    public string? Mailto { get; }

    /// <summary>Your own link, mailbox or both.</summary>
    public static EmailUnsubscribe Custom(Uri? url = null, string? mailto = null)
    {
        if (url is null && mailto is null) throw new ArgumentException("A custom unsubscribe needs a URL, a mailbox or both.");
        if (url is { IsAbsoluteUri: false }) throw new ArgumentException("The unsubscribe URL must be absolute.", nameof(url));
        return new(false, url, mailto);
    }
}

/// <summary>What the service accepted. Acceptance is not delivery.</summary>
public sealed class SendReceipt
{
    /// <summary>The message.</summary>
    public required Guid MessageId { get; init; }

    /// <summary>True when the idempotency key had already been accepted with the same content.</summary>
    public bool Duplicate { get; init; }

    /// <summary>The key the request was sent with.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>The template version that was rendered, for a template send.</summary>
    public int? TemplateVersion { get; init; }
}
