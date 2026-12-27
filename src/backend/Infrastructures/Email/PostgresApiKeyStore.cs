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
        var (eligibility,serviceId) = await ValidateTargetsAsync(scope,actor,senderIds,groupIds,ct);
        if (eligibility != DomainStatus.Success) return new(eligibility);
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
            // Actor and targets were just checked under lock, so the function refuses only for the key limits.
            object? issued;
            try { issued = await command.ExecuteScalarAsync(ct); }
            catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived)
            { return new(DomainStatus.Conflict, Reason: DomainReason.ServiceArchived); }
            if (issued is not DateTime expiry) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
            var expires = new DateTimeOffset(expiry,TimeSpan.Zero);
            await scope.Transaction.CommitAsync(ct);
            return new(DomainStatus.Success,new(credential.Id,name!,expires.AddDays(-lifetimeDays),expires,snapshot,
                ServiceId: serviceId),credential);
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    public async Task<ApiKeyIssueResult> RotateAsync(MembershipActor actor, Guid keyId, int lifetimeDays, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || actor.AdministratorId == Guid.Empty || keyId == Guid.Empty ||
            lifetimeDays is < 1 or > 365) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return new(DomainStatus.Forbidden);
        StoredApiKey current;
        await using (var read = new NpgsqlCommand("""
            SELECT k.id,k.name,k.created_at,k.expires_at,
                ARRAY(SELECT g.target_id FROM email_api_key_grants g WHERE g.tenant_id=k.tenant_id AND g.key_id=k.id AND g.target_kind=1 ORDER BY g.target_id),
                ARRAY(SELECT g.target_id FROM email_api_key_grants g WHERE g.tenant_id=k.tenant_id AND g.key_id=k.id AND g.target_kind=2 ORDER BY g.target_id),
                k.revoked_at,k.replaced_by,k.service_id
            FROM email_api_keys k WHERE k.tenant_id=@tenant AND k.id=@id
            """,scope.Connection,scope.Transaction))
        {
            read.Parameters.AddWithValue("tenant",actor.TenantId);
            read.Parameters.AddWithValue("id",keyId);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new(DomainStatus.NotFound);
            current = ReadKey(reader);
        }
        if (current.RevokedAt is not null || !ApiKeyGrants.IsValid(current.Grants)) return new(DomainStatus.Conflict);
        var senderIds = current.Grants.Where(g=>g.Target==GrantTarget.Sender).Select(g=>g.TargetId).ToArray();
        var groupIds = current.Grants.Where(g=>g.Target==GrantTarget.Group).Select(g=>g.TargetId).ToArray();
        var (eligibility,_) = await ValidateTargetsAsync(scope,actor,senderIds,groupIds,ct);
        if (eligibility != DomainStatus.Success) return new(eligibility);
        var credential = ApiKeyCredential.Generate();
        var digest = credential.CopyDigest();
        try
        {
            await using var command = new NpgsqlCommand("""
                SELECT rystem_api_key_rotate(@tenant,@actor,@version,@old,@id,@digest,@days)
                """,scope.Connection,scope.Transaction);
            command.Parameters.AddWithValue("tenant",actor.TenantId);
            command.Parameters.AddWithValue("actor",actor.AdministratorId);
            command.Parameters.AddWithValue("version",actor.Version);
            command.Parameters.AddWithValue("old",keyId);
            command.Parameters.AddWithValue("id",credential.Id);
            command.Parameters.AddWithValue("digest",digest);
            command.Parameters.AddWithValue("days",lifetimeDays);
            object? rotated;
            try { rotated = await command.ExecuteScalarAsync(ct); }
            catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived)
            { return new(DomainStatus.Conflict, Reason: DomainReason.ServiceArchived); }
            if (rotated is not DateTime expiry) return new(DomainStatus.Conflict);
            var expires = new DateTimeOffset(expiry,TimeSpan.Zero);
            await scope.Transaction.CommitAsync(ct);
            return new(DomainStatus.Success,new(credential.Id,current.Name,expires.AddDays(-lifetimeDays),expires,current.Grants,
                ServiceId: current.ServiceId),credential);
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    public async Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid keyId, CancellationToken ct)
    {
        if (actor.TenantId == Guid.Empty || actor.AdministratorId == Guid.Empty || keyId == Guid.Empty)
            return DomainStatus.Invalid;
        await using var scope = await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return DomainStatus.Forbidden;
        await using var command = new NpgsqlCommand("SELECT rystem_api_key_revoke(@tenant,@actor,@version,@id)",scope.Connection,scope.Transaction);
        command.Parameters.AddWithValue("tenant",actor.TenantId);
        command.Parameters.AddWithValue("actor",actor.AdministratorId);
        command.Parameters.AddWithValue("version",actor.Version);
        command.Parameters.AddWithValue("id",keyId);
        if (await command.ExecuteScalarAsync(ct) is not true) return DomainStatus.NotFound;
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    /// <returns>The one service of every target: targets of two services are like targets that do not exist.</returns>
    private async Task<(DomainStatus, Guid)> ValidateTargetsAsync(TenantTransaction scope, MembershipActor actor,
        Guid[] senderIds, Guid[] groupIds, CancellationToken ct)
    {
        var services = new HashSet<Guid>();
        // Current admission is application policy; the issuance function independently rechecks DB state.
        foreach (var id in senderIds.Order())
        {
            SenderIdentity sender;
            await using (var read = new NpgsqlCommand("""
                SELECT domain_id,address,enabled,service_id FROM email_senders WHERE tenant_id=@tenant AND id=@id FOR UPDATE
                """,scope.Connection,scope.Transaction))
            {
                read.Parameters.AddWithValue("tenant",actor.TenantId);
                read.Parameters.AddWithValue("id",id);
                await using var reader = await read.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return (DomainStatus.NotFound, default);
                sender = new(actor.TenantId,id,reader.GetGuid(0),reader.GetString(1),reader.GetBoolean(2));
                services.Add(reader.GetGuid(3));
            }
            var domain = await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope,actor.TenantId,sender.DomainId,ct);
            if (domain is null) return (DomainStatus.Conflict, default);
            await using var clock = new NpgsqlCommand("SELECT clock_timestamp()",scope.Connection,scope.Transaction);
            var now = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(ct))!,TimeSpan.Zero);
            if (!sender.IsEligible(domain.Domain,true,now,policy)) return (DomainStatus.Conflict, default);
        }
        foreach (var id in groupIds.Order())
        {
            await using var check = new NpgsqlCommand("SELECT enabled,service_id FROM email_sender_groups WHERE tenant_id=@tenant AND id=@id FOR UPDATE",scope.Connection,scope.Transaction);
            check.Parameters.AddWithValue("tenant",actor.TenantId);
            check.Parameters.AddWithValue("id",id);
            await using var reader = await check.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return (DomainStatus.NotFound, default);
            if (!reader.GetBoolean(0)) return (DomainStatus.Conflict, default);
            services.Add(reader.GetGuid(1));
        }
        return services.Count == 1 ? (DomainStatus.Success, services.Single()) : (DomainStatus.NotFound, default);
    }

    public async Task<ApiKeyListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null)
    {
        if (actor.TenantId == Guid.Empty || limit is < 1 or > 100) return new(DomainStatus.Invalid);
        await using var scope = await database.OpenAsync(actor.TenantId,ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope,actor,ct)) return new(DomainStatus.Forbidden);
        await using var command = new NpgsqlCommand("""
            SELECT k.id,k.name,k.created_at,k.expires_at,
                ARRAY(SELECT g.target_id FROM email_api_key_grants g WHERE g.tenant_id=k.tenant_id AND g.key_id=k.id AND g.target_kind=1 ORDER BY g.target_id),
                ARRAY(SELECT g.target_id FROM email_api_key_grants g WHERE g.tenant_id=k.tenant_id AND g.key_id=k.id AND g.target_kind=2 ORDER BY g.target_id),
                k.revoked_at,k.replaced_by,k.service_id
            FROM email_api_keys k WHERE k.tenant_id=@tenant AND (@after IS NULL OR k.id>@after)
                AND (@service IS NULL OR k.service_id=@service)
            ORDER BY k.id LIMIT @limit
            """,scope.Connection,scope.Transaction);
        command.Parameters.AddWithValue("tenant",actor.TenantId);
        command.Parameters.AddWithValue("after",NpgsqlDbType.Uuid,(object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("service",NpgsqlDbType.Uuid,(object?)serviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("limit",limit);
        var keys = new List<StoredApiKey>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) keys.Add(ReadKey(reader));
        return new(DomainStatus.Success,keys);
    }

    private static StoredApiKey ReadKey(NpgsqlDataReader reader)
    {
        var grants = reader.GetFieldValue<Guid[]>(4).Select(id => new SendGrant("email.send",GrantTarget.Sender,id))
            .Concat(reader.GetFieldValue<Guid[]>(5).Select(id => new SendGrant("email.send",GrantTarget.Group,id))).ToArray();
        return new(reader.GetGuid(0),reader.GetString(1),reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetFieldValue<DateTimeOffset>(3),grants,
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.GetGuid(8));
    }
}
