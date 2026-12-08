using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresRecipientSuppressionStore(TenantDatabase database) : IRecipientSuppressionStore
{
    public async Task<DomainStatus> AddAsync(MembershipActor actor,string? address,CancellationToken ct)
    {
        if (actor.TenantId==Guid.Empty || actor.AdministratorId==Guid.Empty ||
            SenderAddress.Normalize(address) is not { } normalized) return DomainStatus.Invalid;
        await using var scope=await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return DomainStatus.Forbidden;
        await using var command=new NpgsqlCommand("SELECT rystem_api_key_suppression_add(@tenant,@actor,@version,@address)",scope.Connection,scope.Transaction);
        Bind(command,actor);
        command.Parameters.AddWithValue("address",normalized.ToLowerInvariant());
        var status=await command.ExecuteScalarAsync(ct) switch
        {
            1 => DomainStatus.Success,
            2 => DomainStatus.Conflict,
            3 => DomainStatus.Invalid,
            _ => DomainStatus.Forbidden
        };
        if (status==DomainStatus.Success) await scope.Transaction.CommitAsync(ct);
        return status;
    }

    public async Task<DomainStatus> ReleaseAsync(MembershipActor actor,string? address,Guid revision,string? reason,CancellationToken ct)
    {
        if (actor.TenantId==Guid.Empty || actor.AdministratorId==Guid.Empty || revision==Guid.Empty ||
            reason is not ("confirmed_error" or "confirmed_reconsent") ||
            SenderAddress.Normalize(address) is not { } normalized) return DomainStatus.Invalid;
        await using var scope=await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return DomainStatus.Forbidden;
        await using var command=new NpgsqlCommand("SELECT rystem_api_key_suppression_release(@tenant,@actor,@version,@address,@revision,@reason)",scope.Connection,scope.Transaction);
        Bind(command,actor);
        command.Parameters.AddWithValue("address",normalized.ToLowerInvariant());
        command.Parameters.AddWithValue("revision",revision);
        command.Parameters.AddWithValue("reason",reason);
        var status=await command.ExecuteScalarAsync(ct) switch
        {
            1 => DomainStatus.Success,
            2 => DomainStatus.Conflict,
            3 => DomainStatus.Invalid,
            _ => DomainStatus.Forbidden
        };
        if (status==DomainStatus.Success) await scope.Transaction.CommitAsync(ct);
        return status;
    }

    public async Task<RecipientSuppressionList> ListAsync(MembershipActor actor,string? after,int limit,CancellationToken ct)
    {
        var normalized=after is null ? null : SenderAddress.Normalize(after)?.ToLowerInvariant();
        if (actor.TenantId==Guid.Empty || actor.AdministratorId==Guid.Empty || limit is <1 or >100 ||
            (after is not null && normalized is null)) return new(DomainStatus.Invalid);
        await using var scope=await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return new(DomainStatus.Forbidden);
        await using var command=new NpgsqlCommand("SELECT * FROM rystem_api_key_suppression_list(@tenant,@actor,@version,@after,@limit)",scope.Connection,scope.Transaction);
        Bind(command,actor);
        command.Parameters.AddWithValue("after",NpgsqlDbType.Text,(object?)normalized??DBNull.Value);
        command.Parameters.AddWithValue("limit",limit);
        var entries=new List<RecipientSuppression>();
        await using var reader=await command.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct)) entries.Add(new(reader.GetString(0),reader.GetFieldValue<DateTimeOffset>(1),reader.IsDBNull(2)?null:reader.GetGuid(2),reader.GetGuid(3),reader.GetBoolean(4),reader.GetBoolean(5)));
        return new(DomainStatus.Success,entries);
    }

    private static void Bind(NpgsqlCommand command,MembershipActor actor)
    {
        command.Parameters.AddWithValue("tenant",actor.TenantId);
        command.Parameters.AddWithValue("actor",actor.AdministratorId);
        command.Parameters.AddWithValue("version",actor.Version);
    }
}
