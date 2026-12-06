using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Internal primitive only, not sender authorization or permission to hand off SMTP.</summary>
public sealed class CurrentDkimSigner(IDkimSigningSnapshotStore store, DkimMimeSigner signer, DomainAdmissionPolicy policy)
{
    private static readonly SemaphoreSlim Slots = new(1, 1);

    public async Task<byte[]?> TrySignAsync(Guid tenantId, Guid domainId, string expectedFrom, byte[] mime, CancellationToken ct)
    {
        if (!await Slots.WaitAsync(0, ct)) return null;
        try
        {
            var snapshot = await store.ReadAsync(tenantId, domainId, ct);
            if (snapshot is null || snapshot.Key.PublicKey.Identity.TenantId != tenantId ||
                snapshot.Key.PublicKey.Identity.DomainId != domainId ||
                !policy.IsAllowed(snapshot.Key.PublicKey.Identity.DomainName)) return null;
            ct.ThrowIfCancellationRequested();
            var signed = signer.Sign(mime, snapshot.Key, snapshot.Key.PublicKey.Identity, expectedFrom);
            ct.ThrowIfCancellationRequested();
            return await store.IsCurrentAsync(snapshot, ct) ? signed : null;
        }
        finally { Slots.Release(); }
    }
}
