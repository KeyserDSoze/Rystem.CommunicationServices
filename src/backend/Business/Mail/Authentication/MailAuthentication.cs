using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Business.Mail.Authentication;

/// <summary>A signed-in mail user. Tenant and principal come from the credential, never from client input.</summary>
/// <param name="Expires">When the token the user signed in with ends; null for an app password. With a token the
/// credential is the linked identity.</param>
public sealed record MailIdentity(Guid TenantId, Guid PrincipalId, Guid CredentialId, string Address,
    DateTimeOffset? Expires = null)
{
    public override string ToString() => "MailIdentity [redacted]";
}

public enum MailAuthStatus { Success, Failed, Throttled, Unavailable }

public sealed record MailAuthResult(MailAuthStatus Status, MailIdentity? Identity = null);

public sealed record MailCredential(Guid TenantId, Guid PrincipalId, Guid CredentialId, byte[] Salt, int Iterations,
    byte[] Digest, MailScopes Scopes)
{
    public override string ToString() => "MailCredential [redacted]";
}

/// <summary>SHA-256 of the account and source, the source and the account.</summary>
public sealed record ThrottleKeys(byte[] Pair, byte[] Source, byte[] Account)
{
    private const int MaximumText = 320;

    /// <summary>One IPv6 network is one source: its holder can choose any address in it. Sign-ins of different kinds
    /// are counted apart, so that guessing at one does not lock the user out of the other.</summary>
    public static ThrottleKeys For(string? account, IPAddress source, string kind = "")
    {
        account = account is { Length: <= MaximumText } ? account.ToLowerInvariant() : "";
        if (source.IsIPv4MappedToIPv6) source = source.MapToIPv4();
        var origin = source.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(source.GetAddressBytes(), 0, 8) : source.ToString();
        byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(kind + text));
        return new(Hash($"pair\0{account}\0{origin}"), Hash($"source\0{origin}"), Hash($"account\0{account}"));
    }
}

/// <summary>The identity an administrator or a verified address linked to the user who owns a mailbox.</summary>
public sealed record MailTokenLink(Guid TenantId, Guid PrincipalId, Guid LinkId);

public interface IMailCredentialStore
{
    /// <summary>Counts one attempt; false while one of the limits is reached.</summary>
    Task<bool> ReserveAsync(ThrottleKeys keys, CancellationToken ct);
    Task<MailCredential?> FindAsync(string address, string selector, CancellationToken ct);
    /// <summary>Takes a counted attempt back when it could not be judged.</summary>
    Task RefundAsync(ThrottleKeys keys, CancellationToken ct);
    /// <param name="credentialId">The app password, or the linked identity of a token sign-in.</param>
    Task SucceededAsync(ThrottleKeys keys, Guid tenantId, Guid credentialId, string protocol, CancellationToken ct);
    /// <summary>The identity providers of the organization that holds the domain.</summary>
    Task<IReadOnlyList<TokenProvider>> ProvidersAsync(string domain, CancellationToken ct);
    /// <summary>The link that lets this identity into the address's own mailbox, or null.</summary>
    Task<MailTokenLink?> FindLinkAsync(string address, Guid providerId, string subject, CancellationToken ct);
    /// <summary>The scopes of the credential while the session may go on, otherwise null.</summary>
    Task<MailScopes?> CurrentAsync(MailIdentity identity, CancellationToken ct);
}

public interface IMailAuthenticator
{
    Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source, CancellationToken ct);
    /// <summary>A token of the identity provider of the address's organization (OAUTHBEARER, XOAUTH2).</summary>
    Task<MailAuthResult> AuthenticateTokenAsync(string user, string token, MailScopes scope, IPAddress source, CancellationToken ct);
    /// <summary>False once the credential, user, mailbox, domain or organization may no longer be used.</summary>
    Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct);
}

/// <summary>Verifies app passwords (009-US-01). Every failure looks the same whether or not the account exists:
/// the attempt is counted first, and a password that names nothing is still hashed once.</summary>
public sealed class MailAuthenticationService(IMailCredentialStore store, ITenantTokenValidator? tokens = null,
    TimeProvider? clock = null) : IMailAuthenticator
{
    /// <summary>What a token can open: a token names a person, not the purpose of an app password.</summary>
    public const MailScopes TokenScopes = MailScopes.Imap | MailScopes.Smtp;
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    // Hashing is deliberately slow: one processor is left to everything else.
    public static int ConcurrentHashes { get; } = Math.Max(1, Environment.ProcessorCount - 1);
    private static readonly SemaphoreSlim Hashing = new(ConcurrentHashes);
    private static readonly NewAppPassword Decoy = AppPassword.Create();
    public Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source,
        CancellationToken ct) => CountedAsync(user, source,
        (keys, address) => VerifyAsync(keys, address?.Value, secret, scope, ct), ct);

    public Task<MailAuthResult> AuthenticateTokenAsync(string user, string token, MailScopes scope, IPAddress source,
        CancellationToken ct) => CountedAsync(user, source,
        (keys, address) => VerifyTokenAsync(keys, address, token, scope, ct), ct);

    // Every sign-in is counted before it is judged; one that could not be judged is given back.
    private async Task<MailAuthResult> CountedAsync(string user, IPAddress source,
        Func<ThrottleKeys, RecipientAddress?, Task<MailAuthResult>> verify, CancellationToken ct)
    {
        var address = RecipientAddress.TryParse(user);
        var keys = ThrottleKeys.For(address?.Value ?? user, source);
        if (!await store.ReserveAsync(keys, ct)) return new(MailAuthStatus.Throttled);
        var judged = false;
        try
        {
            var result = await verify(keys, address);
            judged = result.Status != MailAuthStatus.Unavailable;
            return result;
        }
        finally
        {
            if (!judged) await RefundAsync(keys);
        }
    }

    private async Task<MailAuthResult> VerifyTokenAsync(ThrottleKeys keys, RecipientAddress? address, string token,
        MailScopes scope, CancellationToken ct)
    {
        var failed = new MailAuthResult(MailAuthStatus.Failed);
        if (tokens is null || address is null || (scope & TokenScopes) != scope || tokens.ClaimedIssuer(token) is not { } issuer)
            return failed;
        // The claimed issuer only chooses among the providers of the address's own organization.
        var provider = (await store.ProvidersAsync(address.Domain, ct)).FirstOrDefault(x => x.Issuer == issuer);
        if (provider is null) return failed;
        var result = await tokens.ValidateAccessTokenAsync(provider, token, ct);
        if (result.Outcome == TokenOutcome.Unavailable) return new(MailAuthStatus.Unavailable);
        if (result.Identity is not { } identity || identity.Expires <= time.GetUtcNow() ||
            await store.FindLinkAsync(address.Value, provider.ProviderId, identity.Subject, ct) is not { } link) return failed;
        await store.SucceededAsync(keys, link.TenantId, link.LinkId, MailScopeNames.Names(scope)[0], ct);
        return new(MailAuthStatus.Success, new(link.TenantId, link.PrincipalId, link.LinkId, address.Value, identity.Expires));
    }

    private async Task RefundAsync(ThrottleKeys keys)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await store.RefundAsync(keys, deadline.Token); }
        // The store is what failed: the attempt stays counted until its window ends.
        catch (Exception) { }
    }

    private async Task<MailAuthResult> VerifyAsync(ThrottleKeys keys, string? address, string secret, MailScopes scope,
        CancellationToken ct)
    {
        var password = AppPassword.TryParse(secret);
        var credential = address is null || password is null ? null : await store.FindAsync(address, password.Selector, ct);
        if (!await Hashing.WaitAsync(TimeSpan.FromSeconds(10), ct)) return new(MailAuthStatus.Unavailable);
        bool matches;
        try
        {
            matches = await Task.Run(() => (password ?? AppPassword.TryParse(Decoy.Text)!).Matches(
                credential?.Salt ?? Decoy.Salt, credential?.Iterations ?? Decoy.Iterations, credential?.Digest ?? Decoy.Digest), ct);
        }
        finally { Hashing.Release(); }
        if (!matches || credential is null || !credential.Scopes.HasFlag(scope)) return new(MailAuthStatus.Failed);
        await store.SucceededAsync(keys, credential.TenantId, credential.CredentialId, MailScopeNames.Names(scope)[0], ct);
        return new(MailAuthStatus.Success, new(credential.TenantId, credential.PrincipalId, credential.CredentialId, address!));
    }

    public async Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct) =>
        (identity.Expires is not { } expires || expires > time.GetUtcNow()) &&
        await store.CurrentAsync(identity, ct) is { } scopes && scopes.HasFlag(scope);
}
