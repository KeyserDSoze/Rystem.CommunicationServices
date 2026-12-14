namespace Rystem.CommunicationServices.Business.Storage;

/// <summary>Internal identity from trusted, tenant-authorized application state.
/// Never bind this directly to an untrusted request.</summary>
public readonly record struct ArtifactKey(Guid TenantId,Guid ObjectId)
{
    public bool IsValid=>TenantId!=Guid.Empty && ObjectId!=Guid.Empty;
    public override string ToString()=>"ArtifactKey [redacted]";
}

public sealed record ArtifactReference(ArtifactKey Key,int Length,string Sha256)
{
    public const int MaximumBytes=8*1024*1024;
    public bool IsValid=>Key.IsValid && Length is >=1 and <=MaximumBytes &&
        Sha256 is {Length:64} && Sha256.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');
    public override string ToString()=>"ArtifactReference [redacted]";
}

public sealed record ArtifactWriteResult(ArtifactReference Reference,bool Stored)
{
    public override string ToString()=>"ArtifactWriteResult [redacted]";
}

/// <summary>Immutable bounded opaque artifacts. Caller encrypts before write,
/// authorizes tenant access and persists the reference independently.
/// No list, overwrite, delete, signing or public URL capability.</summary>
public interface IArtifactStore
{
    Task<ArtifactWriteResult> PutAsync(ArtifactKey key,ReadOnlyMemory<byte> encrypted,CancellationToken ct);
    Task<byte[]> ReadAsync(ArtifactReference reference,CancellationToken ct);
}
