using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Domains.Mail;

public enum UnsubscribeMode { Hosted = 1, Custom = 2 }

/// <summary>What a send request asks of the unsubscribe headers, normalized (002-FR-043). The normalization is our own,
/// because the result is fingerprinted and must not follow the runtime's.</summary>
public sealed record UnsubscribeRequest
{
    public const int MaximumUrlLength = 900;

    private UnsubscribeRequest(UnsubscribeMode mode, string? url, string? mailto) => (Mode, Url, Mailto) = (mode, url, mailto);

    public UnsubscribeMode Mode { get; }
    public string? Url { get; }
    public string? Mailto { get; }
    public string ModeName => Mode == UnsubscribeMode.Hosted ? "hosted" : "custom";
    public override string ToString() => "UnsubscribeRequest [redacted]";

    public static UnsubscribeRequest? TryCreate(string? mode, string? url, string? mailto)
    {
        if (mode == "hosted") return url is null && mailto is null ? new(UnsubscribeMode.Hosted, null, null) : null;
        if (mode != "custom" || url is null && mailto is null) return null;
        var link = url is null ? null : NormalizeUrl(url);
        var address = mailto is null ? null : SenderAddress.Normalize(mailto);
        return (url is null) == (link is null) && (mailto is null) == (address is null)
            ? new(UnsubscribeMode.Custom, link, address) : null;
    }

    /// <summary>Where this platform serves hosted links: scheme and authority only.</summary>
    public static string? NormalizeBaseUrl(string value)
    {
        var url = value.Trim();
        if (url.EndsWith('/')) url = url[..^1];
        return NormalizeUrl(url) is { } normalized && normalized.IndexOfAny(['/', '?'], "https://".Length) < 0
            ? normalized : null;
    }

    /// <summary>An HTTPS URL of a public DNS name: scheme and authority lower-cased, the rest byte for byte.</summary>
    public static string? NormalizeUrl(string url)
    {
        const string scheme = "https://";
        if (url.Length is < 1 or > MaximumUrlLength || !url.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ||
            url.Any(c => c is < '!' or > '~' or '<' or '>' or '"' or '\\' or '#')) return null;
        var end = url.IndexOfAny(['/', '?'], scheme.Length);
        var authority = url[scheme.Length..(end < 0 ? url.Length : end)].ToLowerInvariant();
        var colon = authority.IndexOf(':');
        var host = colon < 0 ? authority : authority[..colon];
        if (colon >= 0)
        {
            var port = authority[(colon + 1)..];
            if (port.Length is < 1 or > 5 || port[0] == '0' || !port.All(char.IsAsciiDigit) ||
                int.Parse(port, System.Globalization.CultureInfo.InvariantCulture) > 65535) return null;
        }
        // Normalizing must change nothing, which also refuses a trailing dot and a user name.
        return DomainName.Normalize(host) == host ? scheme + authority + (end < 0 ? string.Empty : url[end..]) : null;
    }
}

public static class UnsubscribeHeaders
{
    public const string OneClick = "List-Unsubscribe=One-Click";

    /// <returns>The List-Unsubscribe value, the URL first; null when there is neither.</returns>
    public static string? Value(string? url, string? mailto)
    {
        var values = new[] { url is null ? null : "<" + url + ">", mailto is null ? null : "<" + MailtoUri(mailto) + ">" };
        var present = string.Join(", ", values.Where(x => x is not null));
        return present.Length == 0 ? null : present;
    }

    public static string MailtoUri(string address) => "mailto:" + Encode(address);

    // RFC 6068: everything of the mailbox name that a mail client could read as part of the URI is percent-encoded.
    private static string Encode(string address)
    {
        var at = address.LastIndexOf('@');
        var local = string.Concat(address[..at].Select(c => char.IsAsciiLetterOrDigit(c) || "-._~+".Contains(c)
            ? c.ToString() : "%" + ((int)c).ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
        return local + address[at..];
    }
}
