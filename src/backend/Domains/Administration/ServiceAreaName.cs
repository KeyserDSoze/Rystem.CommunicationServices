using System.Text;

namespace Rystem.CommunicationServices.Domains.Administration;

/// <summary>The name of a service, a named area inside one organization, for example one application (014).</summary>
public static class ServiceAreaName
{
    public const int MaximumCharacters = 80;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string? Normalize(string? value)
    {
        // Reject before trimming: trimming would silently drop line breaks and separators.
        if (string.IsNullOrEmpty(value) || value.Length > 1024 || value.Any(Forbidden)) return null;
        try
        {
            var name = value.Normalize(NormalizationForm.FormC).Trim();
            StrictUtf8.GetByteCount(name); // unpaired surrogates
            return name.Length is >= 1 and <= MaximumCharacters ? name : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static bool Forbidden(char c) => char.IsControl(c) || c is '\u2028' or '\u2029' or
        // Bidirectional controls.
        '\u061c' or '\u200e' or '\u200f' or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069');
}
