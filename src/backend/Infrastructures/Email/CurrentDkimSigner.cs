using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Internal signing primitive; durable handoff must independently check the returned revision.</summary>
public sealed class CurrentDkimSigner(IDkimSigningSnapshotStore store, DkimMimeSigner signer, DomainAdmissionPolicy policy,
    OutboundSpool? spool = null) : IOutboxDkimSigner
{
    private static readonly SemaphoreSlim Slots = new(1, 1);

    public async Task<byte[]?> TrySignAsync(Guid tenantId, Guid domainId, string expectedFrom, byte[] mime, CancellationToken ct)
        => (await TrySignBytesAsync(tenantId,domainId,expectedFrom,mime,false,ct))?.Signed;

    public async Task<SignedOutboundEmail?> SignAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct)
    {
        if (lease is null || unsignedEmail is null || OutboundEnvelope.TryCreate(lease,policy) is not { } expected ||
            !expected.Matches(unsignedEmail.Envelope)) return null;
        if (expected.Attachments.Count>0) return await SignSpooledAsync(lease,unsignedEmail,ct);
        var mime=unsignedEmail.CopyMime();
        try
        {
            var result=await TrySignBytesAsync(lease.Fence.TenantId,lease.Fence.DomainId,lease.Fence.Address,mime,expected.Stored,ct);
            if(result is null) return null;
            var (signed,revision)=result.Value;
            try
            {
                return revision.Matches(lease.Fence) ? new(unsignedEmail.WithSignedMime(signed),revision) : null;
            }
            finally { CryptographicOperations.ZeroMemory(signed); }
        }
        finally { CryptographicOperations.ZeroMemory(mime); }
    }

    private async Task<SignedOutboundEmail?> SignSpooledAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct)
    {
        if (spool is null) return null;
        using var mime=unsignedEmail.Open();
        var result=await TrySignCoreAsync(lease.Fence.TenantId,lease.Fence.DomainId,
            key => signer.SignSpooledAsync(mime,spool,key,key.PublicKey.Identity,lease.Fence.Address,ct),
            signed => signed.Dispose(),ct);
        if(result is null) return null;
        var (spooled,revision)=result.Value;
        if(revision.Matches(lease.Fence)) return new(unsignedEmail.WithSignedMime(spooled),revision);
        spooled.Dispose();
        return null;
    }

    private Task<(byte[] Signed,DkimHandoffRevision Revision)?> TrySignBytesAsync(Guid tenantId, Guid domainId,
        string expectedFrom, byte[] mime, bool stored, CancellationToken ct) => TrySignCoreAsync(tenantId, domainId,
        key => Task.FromResult(stored ? signer.SignStored(mime, key, key.PublicKey.Identity, expectedFrom)
            : signer.Sign(mime, key, key.PublicKey.Identity, expectedFrom)),
        signed => CryptographicOperations.ZeroMemory(signed), ct);

    private async Task<(T Signed,DkimHandoffRevision Revision)?> TrySignCoreAsync<T>(Guid tenantId, Guid domainId,
        Func<DkimProtectedKey, Task<T>> sign, Action<T> discard, CancellationToken ct) where T : class
    {
        if (!await Slots.WaitAsync(0, ct)) return null;
        T? signed=null;
        try
        {
            var snapshot = await store.ReadAsync(tenantId, domainId, ct);
            if (snapshot is null || snapshot.Key.PublicKey.Identity.TenantId != tenantId ||
                snapshot.Key.PublicKey.Identity.DomainId != domainId ||
                !policy.IsAllowed(snapshot.Key.PublicKey.Identity.DomainName)) return null;
            ct.ThrowIfCancellationRequested();
            signed = await sign(snapshot.Key);
            ct.ThrowIfCancellationRequested();
            if (!await store.IsCurrentAsync(snapshot, ct)) return null;
            var revision=new DkimHandoffRevision(tenantId,domainId,snapshot.Key.PublicKey.Identity.KeyId,
                snapshot.DomainVersion,snapshot.PublicationVersion);
            var result=signed;
            signed=null;
            return (result,revision);
        }
        finally
        {
            if(signed is not null) discard(signed);
            Slots.Release();
        }
    }
}
