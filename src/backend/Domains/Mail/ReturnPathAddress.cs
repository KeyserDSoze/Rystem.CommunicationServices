namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>The envelope sender that brings reports back (002-FR-031): b+token@label.domain. The token is the only
/// thing that identifies the message, and it appears in no header.</summary>
public static class ReturnPathAddress
{
    public const string DefaultLabel = "bounce";

    public static string Format(Guid token, string label, string domain)
    {
        if (token == Guid.Empty) throw new ArgumentException("A token is required.", nameof(token));
        if (!IsValidLabel(label)) throw new ArgumentException("Not a return-path label.", nameof(label));
        ArgumentException.ThrowIfNullOrEmpty(domain);
        return "b+" + token.ToString("N") + "@" + label + "." + domain;
    }

    public static bool TryParse(string? address, string label, out Guid token, out string domain)
    {
        token = default;
        domain = "";
        var value = address?.ToLowerInvariant() ?? "";
        var at = value.IndexOf('@');
        if (at != 34 || !value.StartsWith("b+", StringComparison.Ordinal) || value.LastIndexOf('@') != at) return false;
        var host = value[(at + 1)..];
        if (!IsValidLabel(label) || !host.StartsWith(label + ".", StringComparison.Ordinal) ||
            !Guid.TryParseExact(value[2..at], "N", out var parsed) || parsed == Guid.Empty) return false;
        var rest = host[(label.Length + 1)..];
        if (!rest.Contains('.')) return false;
        (token, domain) = (parsed, rest);
        return true;
    }

    /// <summary>The token and the whole host of a report address, whatever the return-path label, which only the
    /// platform settings know. The all-zero token is the preflight probe.</summary>
    public static bool TryRead(string? address, out Guid token, out string host)
    {
        token = default;
        host = "";
        var value = address?.ToLowerInvariant() ?? "";
        var at = value.IndexOf('@');
        if (at != 34 || !value.StartsWith("b+", StringComparison.Ordinal) ||
            !Guid.TryParseExact(value[2..at], "N", out var parsed) || HostName.Normalize(value[(at + 1)..]) is not { } name ||
            name.Length != value.Length - at - 1) return false;
        (token, host) = (parsed, name);
        return true;
    }

    public static bool IsValidLabel(string? label) => label is { Length: > 0 and <= 63 } && label[0] != '-' &&
        label[^1] != '-' && label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}
