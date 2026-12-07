using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public enum ApiKeyAuthenticationStatus { Invalid, Success, Throttled }
public sealed record AuthenticatedApiKey(Guid TenantId, Guid KeyId, DateTimeOffset ExpiresAt);
public sealed record ApiKeyAuthenticationResult(ApiKeyAuthenticationStatus Status, AuthenticatedApiKey? Identity = null);

// Trusted, transient lookup material. Not a public response or authorization decision.
public sealed record ApiKeyAuthenticationLookup(ApiKeyAuthenticationStatus Status, AuthenticatedApiKey? Identity = null,
    [property: JsonIgnore] byte[]? Digest = null)
{
    public override string ToString() => Status.ToString();
}

public interface IApiKeyAuthenticationStore
{
    Task<ApiKeyAuthenticationLookup> LookupAsync(Guid publicId, CancellationToken ct);
    Task<bool> IsCurrentAsync(AuthenticatedApiKey identity, CancellationToken ct);
}

public sealed class ApiKeyAuthenticationService(IApiKeyAuthenticationStore store)
{
    public async Task<ApiKeyAuthenticationResult> AuthenticateAsync(string? token, CancellationToken ct = default)
    {
        var parsed = ApiKeyCredential.TryDigest(token,out var id,out var candidate);
        if (!parsed) candidate = new byte[ApiKeyCredential.DigestLength];
        byte[]? digest = null;
        try
        {
            // Invalid syntax consumes the same bounded admission as unknown or valid IDs.
            var lookup = await store.LookupAsync(parsed ? id : Guid.Empty,ct);
            digest = lookup.Digest;
            var expected = digest is { Length: ApiKeyCredential.DigestLength } ? digest : new byte[ApiKeyCredential.DigestLength];
            var matches = CryptographicOperations.FixedTimeEquals(candidate,expected);
            if (lookup.Status == ApiKeyAuthenticationStatus.Throttled) return new(ApiKeyAuthenticationStatus.Throttled);
            var identity = lookup.Identity;
            if (!parsed || !matches || digest is not { Length: ApiKeyCredential.DigestLength } ||
                lookup.Status != ApiKeyAuthenticationStatus.Success || identity is null ||
                identity.TenantId == Guid.Empty || identity.KeyId != id)
                return new(ApiKeyAuthenticationStatus.Invalid);
            if (!await store.IsCurrentAsync(identity,ct)) return new(ApiKeyAuthenticationStatus.Invalid);
            return new(ApiKeyAuthenticationStatus.Success,identity);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidate);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
        }
    }
}
