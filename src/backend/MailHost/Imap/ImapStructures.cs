using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Domains.Mail.Imap;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>ENVELOPE and BODYSTRUCTURE (RFC 3501 7.4.2). Everything taken from the message is written quoted or as a
/// literal.</summary>
internal static class ImapStructures
{
    public static void Envelope(ImapResponse response, ReadOnlySpan<byte> header)
    {
        var fields = MimeLayout.Fields(header);
        string? First(string name) => fields.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        InternetAddressList? Addresses(string name) =>
            First(name) is { Length: > 0 } value && InternetAddressList.TryParse(value, out var list) && list.Count > 0 ? list : null;

        var from = Addresses("From");
        response.Raw("(").String(First("Date")).Raw(" ").String(First("Subject"));
        foreach (var list in new[] { from, Addresses("Sender") ?? from, Addresses("Reply-To") ?? from, Addresses("To"),
                     Addresses("Cc"), Addresses("Bcc") })
        {
            response.Raw(" ");
            if (list is null)
            {
                response.Raw("NIL");
                continue;
            }
            response.Raw("(");
            foreach (var address in list) Address(response, address);
            response.Raw(")");
        }
        response.Raw(" ").String(First("In-Reply-To")).Raw(" ").String(First("Message-ID")).Raw(")");
    }

    private static void Address(ImapResponse response, InternetAddress address)
    {
        if (address is GroupAddress group)
        {
            response.Raw("(NIL NIL ").String(Word(group.Name) ?? "").Raw(" NIL)");
            foreach (var member in group.Members) Address(response, member);
            response.Raw("(NIL NIL NIL NIL)");
            return;
        }
        var mailbox = (MailboxAddress)address;
        var at = mailbox.Address.LastIndexOf('@');
        response.Raw("(").String(Word(mailbox.Name)).Raw(" NIL ")
            .String(at < 0 ? mailbox.Address : mailbox.Address[..at]).Raw(" ")
            .String(at < 0 ? "" : mailbox.Address[(at + 1)..]).Raw(")");
    }

    // Names beyond ASCII travel as encoded words (RFC 2047), as they did in the message.
    private static string? Word(string? name) => string.IsNullOrEmpty(name) ? null :
        name.All(c => c is >= ' ' and <= '~') ? name : "=?utf-8?b?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + "?=";

    public static void Body(ImapResponse response, MimePartLayout part, bool extended)
    {
        response.Raw("(");
        if (part.IsMultipart)
        {
            // A multipart has at least one part.
            if (part.Parts.Count == 0) response.Raw("(\"text\" \"plain\" NIL NIL NIL \"7BIT\" 0 0)");
            foreach (var child in part.Parts) Body(response, child, extended);
            response.Raw(" ").String(part.Subtype);
            if (extended)
            {
                response.Raw(" ");
                Parameters(response, part.Parameters);
                response.Raw(" ");
                Disposition(response, part);
                response.Raw(" ").String(part.Language).Raw(" ").String(part.Location);
            }
        }
        else
        {
            var size = part.BodyEnd - part.BodyStart;
            response.String(part.Type).Raw(" ").String(part.Subtype).Raw(" ");
            Parameters(response, part.Parameters);
            response.Raw(" ").String(part.Id).Raw(" ").String(part.Description).Raw(" ")
                .String(string.IsNullOrEmpty(part.Encoding) ? "7BIT" : part.Encoding.ToUpperInvariant()).Raw($" {size}");
            if (part.Message is { } message)
            {
                response.Raw(" ");
                Envelope(response, message.Header);
                response.Raw(" ");
                Body(response, message, extended);
                response.Raw($" {part.Lines}");
            }
            else if (part.Type == "text") response.Raw($" {part.Lines}");
            if (extended)
            {
                response.Raw(" ").String(part.Md5).Raw(" ");
                Disposition(response, part);
                response.Raw(" ").String(part.Language).Raw(" ").String(part.Location);
            }
        }
        response.Raw(")");
    }

    private static void Parameters(ImapResponse response, IReadOnlyList<(string Name, string Value)> parameters)
    {
        if (parameters.Count == 0)
        {
            response.Raw("NIL");
            return;
        }
        for (var i = 0; i < parameters.Count; i++)
            response.Raw(i == 0 ? "(" : " ").String(parameters[i].Name).Raw(" ").String(parameters[i].Value);
        response.Raw(")");
    }

    private static void Disposition(ImapResponse response, MimePartLayout part)
    {
        if (part.Disposition is null)
        {
            response.Raw("NIL");
            return;
        }
        response.Raw("(").String(part.Disposition).Raw(" ");
        Parameters(response, part.DispositionParameters);
        response.Raw(")");
    }
}
