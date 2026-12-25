using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Business.Mail.Authentication;

/// <summary>A signed-in mail user. Tenant and principal come from the credential, never from client input.</summary>
public sealed record MailIdentity(Guid TenantId, Guid PrincipalId, Guid CredentialId, string Address)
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
public sealed record ThrottleKeys(byte[] Pair, byte[] Source, byte[] Account);

public interface IMailCredentialStore
{
    /// <summary>Counts one attempt; false while one of the limits is reached.</summary>
    Task<bool> ReserveAsync(ThrottleKeys keys, CancellationToken ct);
    Task<MailCredential?> FindAsync(string address, string selector, CancellationToken ct);
    /// <summary>Takes a counted attempt back when it could not be judged.</summary>
    Task RefundAsync(ThrottleKeys keys, CancellationToken ct);
    Task SucceededAsync(ThrottleKeys keys, MailCredential credential, string protocol, CancellationToken ct);
    /// <summary>The scopes of the credential while the session may go on, otherwise null.</summary>
    Task<MailScopes?> CurrentAsync(MailIdentity identity, CancellationToken ct);
}

public interface IMailAuthenticator
{
    Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source, CancellationToken ct);
    /// <summary>False once the credential, user, mailbox, domain or organization may no longer be used.</summary>
    Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct);
}

/// <summary>Verifies app passwords (009-US-01). Every failure looks the same whether or not the account exists:
/// the attempt is counted first, and a password that names nothing is still hashed once.</summary>
public sealed class MailAuthenticationService(IMailCredentialStore store) : IMailAuthenticator
{
    // Hashing is deliberately slow: one processor is left to everything else.
    public static int ConcurrentHashes { get; } = Math.Max(1, Environment.ProcessorCount - 1);
    private static readonly SemaphoreSlim Hashing = new(ConcurrentHashes);
    private static readonly NewAppPassword Decoy = AppPassword.Create();
    private const int MaximumText = 320;

    public async Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source,
        CancellationToken ct)
    {
        var address = RecipientAddress.TryParse(user)?.Value;
        var keys = Keys(address ?? (user.Length <= MaximumText ? user.ToLowerInvariant() : ""), source);
        if (!await store.ReserveAsync(keys, ct)) return new(MailAuthStatus.Throttled);
        var judged = false;
        try
        {
            var result = await VerifyAsync(keys, address, secret, scope, ct);
            judged = result.Status != MailAuthStatus.Unavailable;
            return result;
        }
        finally
        {
            if (!judged) await RefundAsync(keys);
        }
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
        await store.SucceededAsync(keys, credential, MailScopeNames.Names(scope)[0], ct);
        return new(MailAuthStatus.Success, new(credential.TenantId, credential.PrincipalId, credential.CredentialId, address!));
    }

    public async Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct) =>
        await store.CurrentAsync(identity, ct) is { } scopes && scopes.HasFlag(scope);

    // One IPv6 network is one source: its holder can choose any address in it.
    private static ThrottleKeys Keys(string account, IPAddress source)
    {
        if (source.IsIPv4MappedToIPv6) source = source.MapToIPv4();
        var origin = source.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(source.GetAddressBytes(), 0, 8) : source.ToString();
        static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return new(Hash($"pair\0{account}\0{origin}"), Hash($"source\0{origin}"), Hash($"account\0{account}"));
    }
}
