namespace Rystem.CommunicationServices.Domains.Email;

public static class SenderGroupName
{
    // Bounded, case-sensitive ASCII names; spaces are allowed internally only.
    public static bool IsValid(string? value) => value is { Length: >= 1 and <= 80 } &&
        char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.');
}
