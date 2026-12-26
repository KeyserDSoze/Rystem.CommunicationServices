using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

/// <summary>Whether every administrator must have a second factor. Only Development and Testing may say no.</summary>
public sealed record SecondFactorPolicy(bool Required);

public enum MfaStatus { Success, PasswordRejected, CodeRejected, Throttled, Forbidden }
public sealed record MfaEnrolment(string Secret, string Uri)
{
    public override string ToString() => "MfaEnrolment";
}
public sealed record MfaResult(MfaStatus Status, MfaEnrolment? Enrolment = null, IReadOnlyList<string>? RecoveryCodes = null)
{
    public override string ToString() => Status.ToString();
}

public sealed class MfaService(IMfaStore store, IMfaSecretProtector protector, IAdministratorStore administrators,
    IAdministratorPasswordHasher hasher, IAdminSessionStore sessions, SecondFactorPolicy policy, TimeProvider time)
{
    public Task<MfaFactor?> FindAsync(Guid tenantId, Guid administratorId, CancellationToken ct) =>
        store.FindAsync(tenantId, administratorId, ct);

    /// <summary>Accepts an authenticator code or an unused recovery code, once. A secret that cannot be read
    /// accepts nothing.</summary>
    public async Task<bool> VerifyAsync(Administrator admin, MfaFactor factor, string code, CancellationToken ct)
    {
        if (factor.Secret is null || protector.Unprotect(admin.TenantId, admin.Id, factor.Secret) is not { } secret)
            return false;
        var accepted = false;
        if (Totp.Match(secret, code, time.GetUtcNow(), 0) is { } step)
            accepted = await store.UseStepAsync(admin.TenantId, admin.Id, factor.Secret, step, ct);
        else if (RecoveryCodes.Normalize(code) is { } recovery)
            accepted = await store.UseRecoveryCodeAsync(admin.TenantId, admin.Id, RecoveryCodes.Digest(recovery), ct);
        if (!accepted) await store.RecordFailureAsync(admin.TenantId, admin.Id, ct);
        return accepted;
    }

    /// <summary>A new secret, shown once. Replacing a factor in use needs the password and a current code.</summary>
    public async Task<MfaResult> StartAsync(Guid tenantId, Guid administratorId, long version, string? password, string? code,
        CancellationToken ct)
    {
        if (await ActorAsync(tenantId, administratorId, version, ct) is not { } admin) return new(MfaStatus.Forbidden);
        if ((await store.FindAsync(tenantId, administratorId, ct))?.Secret is not null &&
            await ConfirmIdentityAsync(admin, password, code, ct) is var refused && refused != MfaStatus.Success)
            return new(refused);
        var secret = Totp.NewSecret();
        if (!await store.StartAsync(admin, protector.Protect(tenantId, administratorId, secret), ct))
            return new(MfaStatus.Forbidden);
        // The organization prefix tells apart accounts with the same name in the authenticator app.
        var account = admin.Username + "@" + tenantId.ToString("N")[..8];
        return new(MfaStatus.Success, new(Totp.Base32(secret), Totp.ProvisioningUri(account, secret)));
    }

    /// <summary>Proves the authenticator has the pending secret, takes it into use and returns new recovery codes.</summary>
    public async Task<MfaResult> ConfirmAsync(Guid tenantId, Guid administratorId, long version, string? code, CancellationToken ct)
    {
        if (await ActorAsync(tenantId, administratorId, version, ct) is not { } admin) return new(MfaStatus.Forbidden);
        if (!await sessions.ReserveAttemptAsync(PasswordBucket(administratorId), ct)) return new(MfaStatus.Throttled);
        var pending = (await store.FindAsync(tenantId, administratorId, ct))?.PendingSecret;
        if (pending is null || protector.Unprotect(tenantId, administratorId, pending) is not { } secret ||
            Totp.Match(secret, code, time.GetUtcNow(), 0) is not { } step)
            return new(MfaStatus.CodeRejected);
        var codes = RecoveryCodes.Generate();
        return await store.ConfirmAsync(admin, pending, step, Digests(codes), ct)
            ? new(MfaStatus.Success, RecoveryCodes: codes)
            : new(MfaStatus.CodeRejected);
    }

    public async Task<MfaResult> RegenerateAsync(Guid tenantId, Guid administratorId, long version, string? password,
        string? code, CancellationToken ct)
    {
        if (await ActorAsync(tenantId, administratorId, version, ct) is not { } admin) return new(MfaStatus.Forbidden);
        var refused = await ConfirmIdentityAsync(admin, password, code, ct);
        if (refused != MfaStatus.Success) return new(refused);
        var codes = RecoveryCodes.Generate();
        return await store.ReplaceRecoveryCodesAsync(admin, Digests(codes), ct)
            ? new(MfaStatus.Success, RecoveryCodes: codes)
            : new(MfaStatus.Forbidden);
    }

    /// <summary>The signed-in administrator confirms an action on someone else with their own code.</summary>
    public async Task<MfaStatus> ConfirmActorAsync(Guid tenantId, Guid administratorId, string? code, CancellationToken ct)
    {
        var factor = await store.FindAsync(tenantId, administratorId, ct);
        if (factor?.Secret is null) return policy.Required ? MfaStatus.Forbidden : MfaStatus.Success;
        if (string.IsNullOrEmpty(code)) return MfaStatus.CodeRejected;
        if (await administrators.FindAsync(tenantId, administratorId, ct) is not { } admin) return MfaStatus.Forbidden;
        if (factor.Blocked || !await sessions.ReserveAttemptAsync(PasswordBucket(administratorId), ct)) return MfaStatus.Throttled;
        return await VerifyAsync(admin, factor, code, ct) ? MfaStatus.Success : MfaStatus.CodeRejected;
    }

    private async Task<MfaStatus> ConfirmIdentityAsync(Administrator admin, string? password, string? code, CancellationToken ct)
    {
        // An account of an identity provider has no password: a current code alone confirms.
        if (!admin.IsExternal && (password is null || password.Length is < 1 or > 128)) return MfaStatus.PasswordRejected;
        if (!await sessions.ReserveAttemptAsync(PasswordBucket(admin.Id), ct)) return MfaStatus.Throttled;
        if (!admin.IsExternal && !hasher.Verify(admin.PasswordHash, password!)) return MfaStatus.PasswordRejected;
        var factor = await store.FindAsync(admin.TenantId, admin.Id, ct);
        if (factor?.Secret is null) return MfaStatus.Forbidden;
        if (string.IsNullOrEmpty(code)) return MfaStatus.CodeRejected;
        if (factor.Blocked) return MfaStatus.Throttled;
        return await VerifyAsync(admin, factor, code, ct) ? MfaStatus.Success : MfaStatus.CodeRejected;
    }

    private async Task<Administrator?> ActorAsync(Guid tenantId, Guid administratorId, long version, CancellationToken ct) =>
        await administrators.FindAsync(tenantId, administratorId, ct) is { MustChangePassword: false } admin &&
            admin.Version == version ? admin : null;

    private static string PasswordBucket(Guid administratorId) => "password:" + administratorId.ToString("N");

    private static byte[][] Digests(IReadOnlyList<string> codes) =>
        codes.Select(x => RecoveryCodes.Digest(RecoveryCodes.Normalize(x)!)).ToArray();
}
