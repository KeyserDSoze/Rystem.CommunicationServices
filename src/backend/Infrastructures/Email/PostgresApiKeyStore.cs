using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresApiKeyStore(TenantDatabase database, DomainAdmissionPolicy policy) : IApiKeyStore
{
    public async Task<ApiKeyIssueResult> IssueAsync(MembershipActor actor, string? name, int lifetimeDays,
        IReadOnlyCollection<SendGrant>? grants, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || actor.AdministratorId == Guid.Empty ||
            !SenderGroupName.IsValid(name) || lifetimeDays is < 1 or > 365 ||
            grants is null || grants.Count is < 1 or > ApiKeyGrants.Maximum) return new(DomainStatus.Invalid);
        var snapshot = grants.Take(ApiKeyGrants.Maximum+1).ToArray();
        if (!ApiKeyGrants.IsValid(snapshot)) return new(DomainStatus.Invalid);
        var senderIds = snapshot.Where(g => g.Target == GrantTarget.Sender).Select(g => g.TargetId).ToArray();
        var groupIds = snapshot.Where(g => g.Target == GrantTarget.Group).Select(g => g.TargetId).ToArray();
        await using var scope = await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return new(DomainStatus.Forbidden);
        // Current admission is application policy; the issuance function independently rechecks DB state.
        foreach (var id in senderIds.Order())
        {
            SenderIdentity sender;
            await using (var read = new NpgsqlCommand("""
                SELECT domain_id,address,enabled FROM email_senders WHERE tenant_id=@tenant AND id=@id FOR UPDATE
                """,scope.Connection,scope.Transaction))
            {
                read.Parameters.AddWithValue("tenant",actor.TenantId);
                read.Parameters.AddWithValue("id",id);
                await using var reader = await read.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return new(DomainStatus.NotFound);
                sender = new(actor.TenantId,id,reader.GetGuid(0),reader.GetString(1),reader.GetBoolean(2));
            }
            var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope,actor.TenantId,sender.DomainId,ct);
            if (domain is null) return new(DomainStatus.Conflict);
            await using var clock = new NpgsqlCommand("SELECT clock_timestamp()",scope.Connection,scope.Transaction);
            var now = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(ct))!,TimeSpan.Zero);
            if (!sender.IsEligible(domain.Domain,true,now,policy)) return new(DomainStatus.Conflict);
        }
        foreach (var id in groupIds.Order())
        {
            await using var check = new NpgsqlCommand("SELECT enabled FROM email_sender_groups WHERE tenant_id=@tenant AND id=@id FOR UPDATE",scope.Connection,scope.Transaction);
            check.Parameters.AddWithValue("tenant",actor.TenantId);
            check.Parameters.AddWithValue("id",id);
            var enabled = await check.ExecuteScalarAsync(ct);
            if (enabled is null) return new(DomainStatus.NotFound);
            if (enabled is not true) return new(DomainStatus.Conflict);
        }
        var credential = ApiKeyCredential.Generate();
        var digest = credential.CopyDigest();
        try
        {
            await using var command = new NpgsqlCommand("""
                SELECT rystem_api_key_issue(@tenant,@actor,@version,@id,@name,@digest,@days,@senders,@groups)
                """,scope.Connection,scope.Transaction);
            command.Parameters.AddWithValue("tenant",actor.TenantId);
            command.Parameters.AddWithValue("actor",actor.AdministratorId);
            command.Parameters.AddWithValue("version",actor.Version);
            command.Parameters.AddWithValue("id",credential.Id);
            command.Parameters.AddWithValue("name",name!);
            command.Parameters.AddWithValue("digest",digest);
            command.Parameters.AddWithValue("days",lifetimeDays);
            command.Parameters.AddWithValue("senders",NpgsqlDbType.Array | NpgsqlDbType.Uuid,senderIds);
            command.Parameters.AddWithValue("groups",NpgsqlDbType.Array | NpgsqlDbType.Uuid,groupIds);
            if (await command.ExecuteScalarAsync(ct) is not DateTime expiry) return new(DomainStatus.Conflict);
            var expires = new DateTimeOffset(expiry,TimeSpan.Zero);
            await scope.Transaction.CommitAsync(ct);
            return new(DomainStatus.Success,new(credential.Id,name!,expires.AddDays(-lifetimeDays),expires,snapshot),credential);
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    public async Task<ApiKeyListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || limit is < 1 or > 100) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return new(DomainStatus.Forbidden);
        await using var command = new NpgsqlCommand("""
            SELECT k.id,k.name,k.created_at,k.expires_at,
                ARRAY(SELECT g.target_id FROM email_api_key_grants g WHERE g.tenant_id=k.tenant_id AND g.key_id=k.id AND g.target_kind=1 ORDER BY g.target_id),
                ARRAY(SELECT g.target_id FROM email_api_key_grants g WHERE g.tenant_id=k.tenant_id AND g.key_id=k.id AND g.target_kind=2 ORDER BY g.target_id)
            FROM email_api_keys k WHERE k.tenant_id=@tenant AND (@after IS NULL OR k.id>@after)
            ORDER BY k.id LIMIT @limit
            """,scope.Connection,scope.Transaction);
        command.Parameters.AddWithValue("tenant",actor.TenantId);
        command.Parameters.AddWithValue("after",NpgsqlDbType.Uuid,(object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit",limit);
        var keys = new List<StoredApiKey>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var grants = reader.GetFieldValue<Guid[]>(4).Select(id => new SendGrant("email.send",GrantTarget.Sender,id))
                .Concat(reader.GetFieldValue<Guid[]>(5).Select(id => new SendGrant("email.send",GrantTarget.Group,id))).ToArray();
            keys.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetFieldValue<DateTimeOffset>(3),grants));
        }
        return new(DomainStatus.Success,keys);
    }
}
