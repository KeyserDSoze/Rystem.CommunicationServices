namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record Administrator(Guid TenantId, Guid Id, string Username, string PasswordHash,
    bool MustChangePassword, long Version, bool IsBootstrap = false)
{
    public static bool IsAcceptableReplacement(string? password) =>
        password is { Length: >= 15 and <= 128 } && !string.IsNullOrWhiteSpace(password);

    public override string ToString() => $"Administrator {Id} (tenant {TenantId})";
}
