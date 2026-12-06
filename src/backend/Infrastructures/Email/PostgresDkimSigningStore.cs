using Npgsql;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed record DkimSigningSnapshot(DkimProtectedKey Key, long DomainVersion, long PublicationVersion);
public sealed class PostgresDkimSigningStore(string connectionString) : IAsyncDisposable
{
    private readonly NpgsqlDataSource source = NpgsqlDataSource.Create(connectionString);
    public Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct) => throw new NotImplementedException();
    public Task<DkimSigningSnapshot?> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct) => throw new NotImplementedException();
    public Task<bool> IsCurrentAsync(DkimSigningSnapshot snapshot, CancellationToken ct) => throw new NotImplementedException();
    public ValueTask DisposeAsync() => source.DisposeAsync();
}
public sealed class CurrentDkimSigner(PostgresDkimSigningStore store, DkimMimeSigner signer, DomainAdmissionPolicy policy)
{
    public Task<byte[]?> TrySignAsync(Guid tenantId, Guid domainId, string expectedFrom, byte[] mime, CancellationToken ct)
    {
        _ = store; _ = signer; _ = policy;
        throw new NotImplementedException();
    }
}
