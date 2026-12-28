using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>Which URL an endpoint may have (003-FR-017): absolute HTTPS to a DNS name on 443 or 8443, without
/// credentials or fragment, and no name of a cluster or a local network. Where the name leads is checked again before
/// every request.</summary>
public static partial class WebhookUrlRules
{
    public const int MaximumLength = 2048;
    private static readonly string[] Internal = [".svc", ".local", ".internal", ".localhost", ".home.arpa"];

    /// <param name="anyPort">Lab only.</param>
    /// <param name="internalNames">Lab only.</param>
    /// <returns>The normalized URL, or null when it is not allowed.</returns>
    public static Uri? Parse(string? text, bool anyPort = false, bool internalNames = false)
    {
        if (text is not { Length: > 0 and <= MaximumLength } ||
            !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '#')) return null;
        // The authority as written: no user information, no escapes, no bracketed address.
        var authority = text["https://".Length..];
        var end = authority.IndexOfAny(['/', '?']);
        if (end >= 0) authority = authority[..end];
        if (authority.IndexOfAny(['@', '%', '[']) >= 0 || !Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length > 0 || !anyPort && uri.Port is not (443 or 8443))
            return null;
        string host;
        // A full-width @ or / passes so far and only fails when the name is normalized.
        try { host = uri.IdnHost.ToLowerInvariant(); }
        catch (UriFormatException) { return null; }
        if (host.Length > 253 || !Name().IsMatch(host) ||
            !internalNames && Internal.Any(x => host.EndsWith(x, StringComparison.Ordinal))) return null;
        var normalized = new UriBuilder(uri) { Host = host }.Uri;
        return normalized.AbsoluteUri.Length <= MaximumLength ? normalized : null;
    }

    // Two labels or more, the last one starting with a letter, so that nothing reads as an address.
    [GeneratedRegex(@"^([a-z0-9_]([a-z0-9_-]{0,61}[a-z0-9_])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]\z")]
    private static partial Regex Name();
}
