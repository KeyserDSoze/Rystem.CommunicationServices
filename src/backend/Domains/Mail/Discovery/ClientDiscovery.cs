using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Rystem.CommunicationServices.Domains.Mail.Discovery;

/// <summary>The servers a mail program is pointed at; only TLS endpoints exist.</summary>
public sealed record ClientServers(string? ImapHost, string? SubmissionHost);

/// <summary>Automatic settings for mail programs (009-FR-027): Mozilla autoconfig and Outlook Autodiscover. Nothing
/// depends on whether an address exists and nothing is secret.</summary>
public static class ClientDiscovery
{
    public const int MaximumRequestBytes = 4096;
    private const string Request = "http://schemas.microsoft.com/exchange/autodiscover/outlook/requestschema/2006",
        Envelope = "http://schemas.microsoft.com/exchange/autodiscover/responseschema/2006",
        Outlook = "http://schemas.microsoft.com/exchange/autodiscover/outlook/responseschema/2006a";

    public static string Autoconfig(string domain, ClientServers servers)
    {
        XElement Server(string element, string type, string host, int port, string socket) => new(element,
            new XAttribute("type", type), new XElement("hostname", host), new XElement("port", port),
            new XElement("socketType", socket), new XElement("username", "%EMAILADDRESS%"),
            new XElement("authentication", "password-cleartext"));
        var provider = new XElement("emailProvider", new XAttribute("id", domain), new XElement("domain", domain),
            new XElement("displayName", domain), new XElement("displayShortName", domain));
        if (servers.ImapHost is { } imap) provider.Add(Server("incomingServer", "imap", imap, 993, "SSL"));
        if (servers.SubmissionHost is { } smtp)
            provider.Add(Server("outgoingServer", "smtp", smtp, 465, "SSL"), Server("outgoingServer", "smtp", smtp, 587, "STARTTLS"));
        return Write(new XElement("clientConfig", new XAttribute("version", "1.1"), provider));
    }

    /// <summary>The address an Outlook request asks about, or null. No document type is accepted.</summary>
    public static string? RequestedAddress(byte[] body)
    {
        if (body.Length is 0 or > MaximumRequestBytes) return null;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(body), new()
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumRequestBytes
            });
            var document = XDocument.Load(reader);
            XNamespace ns = Request;
            var address = document.Root?.Name == ns + "Autodiscover"
                ? document.Root.Element(ns + "Request")?.Element(ns + "EMailAddress")?.Value.Trim() : null;
            return address is { Length: > 0 and <= 320 } && !address.Any(char.IsControl) ? address : null;
        }
        catch (XmlException) { return null; }
    }

    public static string Autodiscover(string address, ClientServers servers)
    {
        XNamespace ns = Outlook;
        XElement Protocol(string type, string host, int port) => new(ns + "Protocol",
            new XElement(ns + "Type", type), new XElement(ns + "Server", host), new XElement(ns + "Port", port),
            new XElement(ns + "DomainRequired", "off"), new XElement(ns + "SPA", "off"), new XElement(ns + "SSL", "on"),
            new XElement(ns + "AuthRequired", "on"), new XElement(ns + "LoginName", address));
        var account = new XElement(ns + "Account", new XElement(ns + "AccountType", "email"),
            new XElement(ns + "Action", "settings"));
        if (servers.ImapHost is { } imap) account.Add(Protocol("IMAP", imap, 993));
        if (servers.SubmissionHost is { } smtp) account.Add(Protocol("SMTP", smtp, 465));
        return Write(new XElement(XName.Get("Autodiscover", Envelope), new XElement(ns + "Response", account)));
    }

    /// <summary>The same answer for every domain that has no settings.</summary>
    public static string AutodiscoverError() => Write(new XElement(XName.Get("Autodiscover", Envelope),
        new XElement(XName.Get("Response", Envelope), new XElement(XName.Get("Error", Envelope),
            new XElement(XName.Get("ErrorCode", Envelope), "600"), new XElement(XName.Get("Message", Envelope), "Invalid Request")))));

    private static string Write(XElement root)
    {
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new() { Encoding = new UTF8Encoding(false), Indent = true }))
            new XDocument(root).Save(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
