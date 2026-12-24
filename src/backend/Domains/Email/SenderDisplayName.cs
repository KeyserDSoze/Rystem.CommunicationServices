using System.Text;

namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Administrator-chosen name shown beside a sender address.</summary>
public static class SenderDisplayName
{
    public const int MaximumCharacters = 100;
    public const int MaximumBytes = 200;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string? Normalize(string? value)
    {
        // Reject before trimming: trimming would silently drop line breaks and separators.
        if (string.IsNullOrEmpty(value) || value.Length > 1024 || value.Any(Forbidden)) return null;
        try
        {
            var name = value.Normalize(NormalizationForm.FormC).Trim();
            // Encoded-word syntax (=?...) would be decoded by recipients into unchecked text.
            if (name.Length == 0 || name.Contains("=?", StringComparison.Ordinal) ||
                StrictUtf8.GetByteCount(name) > MaximumBytes || name.EnumerateRunes().Count() > MaximumCharacters) return null;
            return name;
        }
        catch (ArgumentException) { return null; } // unpaired surrogates
    }

    private static bool Forbidden(char c) => char.IsControl(c) ||
        c is '@' or '<' or '>' or '\u2028' or '\u2029' or
        // Bidirectional controls.
        '\u061c' or '\u200e' or '\u200f' or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069');
}
