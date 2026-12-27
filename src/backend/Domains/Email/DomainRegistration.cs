using System.Globalization;
using System.Net;

namespace Rystem.CommunicationServices.Domains.Email;

public sealed record DomainRegistration(Guid TenantId, Guid Id, string Name, string TxtValue,
    bool Verified, DateTimeOffset? VerifiedUntil, bool Enabled, bool Claimed, bool PolicyAllowed = true,
    Guid ServiceId = default)
{
    public string TxtName => "_rystem-verification." + Name;
}

public static class DomainName
{
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024) return null;
        value = value.Trim();
        if (value.EndsWith('.')) value = value[..^1];
        try
        {
            var name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value).ToLowerInvariant();
            if (name.Length > 232 || IPAddress.TryParse(name, out _)) return null;
            var labels = name.Split('.');
            if (labels.Length < 2 || labels.Any(label => label.Length is < 1 or > 63 ||
                label[0] == '-' || label[^1] == '-' ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))) return null;
            if (labels[^1].All(char.IsAsciiDigit)) return null;
            return name;
        }
        catch (ArgumentException) { return null; }
    }
}
