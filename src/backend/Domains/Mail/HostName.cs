using System.Net;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>A DNS name an operator enters: a host, an SPF include or a blocklist zone.</summary>
public static class HostName
{
    /// <returns>Lower case without a trailing dot; null when it is not a name of at least two labels.</returns>
    public static string? Normalize(string? value)
    {
        var name = value?.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || name.Length > 253 || IPAddress.TryParse(name, out _)) return null;
        var labels = name.Split('.');
        return labels.Length > 1 && labels.All(label => label.Length is > 0 and <= 63 && label[0] != '-' &&
            label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ? name : null;
    }
}
