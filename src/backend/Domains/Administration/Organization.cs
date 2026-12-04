namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record Organization(Guid Id, string Name, DateTimeOffset CreatedAt)
{
    public static bool IsValidName(string? name) =>
        name is { Length: >= 1 and <= 120 } && !string.IsNullOrWhiteSpace(name) &&
        !name.Any(char.IsControl);

    public static bool IsValidUsername(string? username) =>
        username is { Length: >= 1 and <= 64 } &&
        username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
