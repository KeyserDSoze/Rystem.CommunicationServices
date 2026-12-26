namespace Rystem.CommunicationServices.Domains.Mail.Authentication;

/// <summary>An organization's identity provider as its administrator describes it (009-FR-004).</summary>
/// <param name="ClientId">The application registered for the mail settings page, or null without web sign-in.</param>
/// <param name="Audiences">Accepted audiences of the tokens mail programs present; empty refuses them.</param>
public sealed record IdentityProviderSettings(string Name, string Issuer, string? ClientId, IReadOnlyList<string> Audiences,
    string? RequiredScope, IReadOnlyList<string> Algorithms, bool LinkByEmail, bool Enabled)
{
    public const int MaximumAudiences = 10;

    /// <summary>Asymmetric only: a shared secret would let anyone who knows it mint tokens.</summary>
    public static readonly IReadOnlyList<string> SupportedAlgorithms =
        ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];

    public static IdentityProviderSettings? Normalize(IdentityProviderSettings? settings)
    {
        if (settings is null) return null;
        var name = settings.Name?.Trim();
        var issuer = settings.Issuer?.Trim();
        if (name is not { Length: > 0 and <= 100 } || name.Any(char.IsControl) || !IsIssuer(issuer)) return null;
        var client = settings.ClientId?.Trim() is { Length: > 0 } id ? id : null;
        var scope = settings.RequiredScope?.Trim() is { Length: > 0 } wanted ? wanted : null;
        var audiences = (settings.Audiences ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct().ToArray();
        var algorithms = (settings.Algorithms ?? []).Distinct().ToArray();
        if (client is not null && !Text(client) || audiences.Length > MaximumAudiences || !audiences.All(Text) ||
            scope is not null && (scope.Length > 100 || scope.Any(x => x is <= ' ' or > '~')) ||
            !algorithms.All(x => SupportedAlgorithms.Contains(x)) || client is null && audiences.Length == 0 ||
            // The page's ID token has the client as audience: only a scope tells a mail program's token from it.
            client is not null && scope is null && audiences.Contains(client))
            return null;
        return settings with
        {
            Name = name, Issuer = issuer!, ClientId = client, Audiences = audiences, RequiredScope = scope,
            Algorithms = algorithms.Length == 0 ? ["RS256"] : algorithms
        };
    }

    private static bool Text(string value) => value.Length <= 255 && !value.Any(x => x is <= ' ' or > '~');

    // Compared exactly with what the provider says, so kept as written.
    private static bool IsIssuer(string? value) => value is { Length: > 0 and <= 300 } &&
        value.StartsWith("https://", StringComparison.Ordinal) && value.AsSpan().IndexOfAny('?', '#', ' ') < 0 &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Host.Length > 0;
}
