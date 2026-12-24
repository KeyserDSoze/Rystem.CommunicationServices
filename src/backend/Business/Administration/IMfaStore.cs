using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

/// <summary>The stored second factor. Secrets are protected; only unused recovery codes are counted.</summary>
public sealed record MfaFactor(byte[]? Secret, byte[]? PendingSecret, int RecoveryCodesRemaining, bool Blocked)
{
    public override string ToString() => "MfaFactor";
}

public interface IMfaStore
{
    Task<MfaFactor?> FindAsync(Guid tenantId, Guid administratorId, CancellationToken ct);
    Task<bool> StartAsync(Administrator admin, byte[] protectedSecret, CancellationToken ct);
    /// <summary>Takes the pending secret into use with new recovery codes and ends every session of the account.</summary>
    Task<bool> ConfirmAsync(Administrator admin, byte[] protectedSecret, long step, byte[][] recoveryDigests, CancellationToken ct);
    /// <summary>False when this time step, or a later one, was already accepted.</summary>
    Task<bool> UseStepAsync(Guid tenantId, Guid administratorId, byte[] protectedSecret, long step, CancellationToken ct);
    Task<bool> UseRecoveryCodeAsync(Guid tenantId, Guid administratorId, byte[] digest, CancellationToken ct);
    Task RecordFailureAsync(Guid tenantId, Guid administratorId, CancellationToken ct);
    Task<bool> ReplaceRecoveryCodesAsync(Administrator admin, byte[][] digests, CancellationToken ct);
}
