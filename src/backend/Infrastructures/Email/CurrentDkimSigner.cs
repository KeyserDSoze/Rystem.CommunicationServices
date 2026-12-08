using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Internal signing primitive; durable handoff must independently check the returned revision.</summary>
public sealed class CurrentDkimSigner(IDkimSigningSnapshotStore store, DkimMimeSigner signer, DomainAdmissionPolicy policy) : IOutboxDkimSigner
{
    private static readonly SemaphoreSlim Slots = new(1, 1);

    public async Task<byte[]?> TrySignAsync(Guid tenantId, Guid domainId, string expectedFrom, byte[] mime, CancellationToken ct)
        => (await TrySignCoreAsync(tenantId,domainId,expectedFrom,mime,ct))?.Mime;

    public async Task<SignedOutboundEmail?> SignAsync(OutboxLease lease,OutboundEmail unsignedEmail,CancellationToken ct)
    {
        if (lease is null || unsignedEmail is null || OutboundEnvelope.TryCreate(lease,policy) is not { } expected ||
            expected.MessageId!=unsignedEmail.Envelope.MessageId ||
            !string.Equals(expected.From,unsignedEmail.Envelope.From,StringComparison.Ordinal) ||
            !string.Equals(expected.InternetMessageId,unsignedEmail.Envelope.InternetMessageId,StringComparison.Ordinal) ||
            !expected.Recipients.SequenceEqual(unsignedEmail.Envelope.Recipients,StringComparer.Ordinal)) return null;
        var mime=unsignedEmail.CopyMime();
        try
        {
            var result=await TrySignCoreAsync(lease.Fence.TenantId,lease.Fence.DomainId,lease.Fence.Address,mime,ct);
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

    private async Task<(byte[] Mime,DkimHandoffRevision Revision)?> TrySignCoreAsync(Guid tenantId, Guid domainId,
        string expectedFrom, byte[] mime, CancellationToken ct)
    {
        if (!await Slots.WaitAsync(0, ct)) return null;
        byte[]? signed=null;
        try
        {
            var snapshot = await store.ReadAsync(tenantId, domainId, ct);
            if (snapshot is null || snapshot.Key.PublicKey.Identity.TenantId != tenantId ||
                snapshot.Key.PublicKey.Identity.DomainId != domainId ||
                !policy.IsAllowed(snapshot.Key.PublicKey.Identity.DomainName)) return null;
            ct.ThrowIfCancellationRequested();
            signed = signer.Sign(mime, snapshot.Key, snapshot.Key.PublicKey.Identity, expectedFrom);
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
            if(signed is not null) CryptographicOperations.ZeroMemory(signed);
            Slots.Release();
        }
    }
}
