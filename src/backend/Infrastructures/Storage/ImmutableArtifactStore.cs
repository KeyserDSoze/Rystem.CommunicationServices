using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Storage;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

public abstract class ImmutableArtifactStore : IArtifactStore
{
    protected static string ObjectName(ArtifactKey key)=>$"v1/{key.TenantId:N}/{key.ObjectId:N}.artifact";

    public async Task<ArtifactWriteResult> PutAsync(ArtifactKey key,ReadOnlyMemory<byte> encrypted,CancellationToken ct)
    {
        if(!key.IsValid || encrypted.Length is <1 or >ArtifactReference.MaximumBytes)
            throw new ArgumentException("Invalid bounded artifact.");
        ct.ThrowIfCancellationRequested();
        var copy=encrypted.ToArray();
        try
        {
            var reference=new ArtifactReference(key,copy.Length,Convert.ToHexString(SHA256.HashData(copy)));
            if(await TryCreateAsync(key,copy,ct)) return new(reference,true);
            var existing=await ReadAsync(reference,ct);
            try
            {
                if(!CryptographicOperations.FixedTimeEquals(existing,copy))
                    throw new InvalidOperationException("Immutable artifact conflict.");
                return new(reference,false);
            }
            finally { CryptographicOperations.ZeroMemory(existing); }
        }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    public async Task<byte[]> ReadAsync(ArtifactReference reference,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if(!reference.IsValid) throw new ArgumentException("Invalid artifact reference.");
        ct.ThrowIfCancellationRequested();
        var bytes=await ReadCoreAsync(reference.Key,reference.Length,ct);
        if(bytes.Length!=reference.Length ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),Convert.FromHexString(reference.Sha256)))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidOperationException("Artifact integrity verification failed.");
        }
        return bytes;
    }

    protected abstract Task<bool> TryCreateAsync(ArtifactKey key,byte[] encrypted,CancellationToken ct);
    protected abstract Task<byte[]> ReadCoreAsync(ArtifactKey key,int length,CancellationToken ct);

    protected static async Task<byte[]> ReadExactAsync(Stream stream,int length,CancellationToken ct)
    {
        var bytes=new byte[length];
        try
        {
            await stream.ReadExactlyAsync(bytes,ct);
            var extra=new byte[1];
            if(await stream.ReadAsync(extra,ct)!=0) throw new InvalidOperationException("Artifact length mismatch.");
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }
}
