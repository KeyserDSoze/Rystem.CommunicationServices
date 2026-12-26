namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record Administrator(Guid TenantId, Guid Id, string Username, string PasswordHash,
    bool MustChangePassword, long Version, bool IsBootstrap = false)
{
    /// <summary>In place of a password hash for an account that signs in with Microsoft Entra ID alone.</summary>
    public const string ExternalHash = "!entra";
    public bool IsExternal => PasswordHash == ExternalHash;

    public static bool IsAcceptableReplacement(string? password) =>
        password is { Length: >= 15 and <= 128 } && !string.IsNullOrWhiteSpace(password);

    /// <summary>A generated secret that someone else chooses and that must be replaced at first access.</summary>
    public static bool IsAcceptableTemporary(string? password) =>
        password is { Length: >= 20 and <= 128 } && !string.IsNullOrWhiteSpace(password);

    public override string ToString() => $"Administrator {Id} (tenant {TenantId})";
}
