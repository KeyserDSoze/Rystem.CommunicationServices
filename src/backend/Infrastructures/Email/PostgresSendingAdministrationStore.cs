using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>An organization reads its own through the tenant role; the operator's functions are the runtime role's.</summary>
public sealed class PostgresSendingAdministrationStore(TenantDatabase database, NpgsqlDataSource runtime)
    : ISendingAdministrationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<string?> ViewAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT rystem_admin_sending_view($1, $2, $3)::text",
            scope.Connection, scope.Transaction);
        Bind(command, actor);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task<string?> OverviewAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = runtime.CreateCommand("SELECT rystem_platform_sending_overview($1, $2, $3)::text");
        Bind(command, actor);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public Task<SendingChangeStatus> SaveSettingsAsync(MembershipActor actor, long version, SendingSettings settings,
        CancellationToken ct) => ChangeAsync("SELECT rystem_platform_sending_settings_save($1, $2, $3, $4, $5)", actor, ct,
        new NpgsqlParameter<long> { TypedValue = version },
        new NpgsqlParameter { Value = JsonSerializer.Serialize(settings, Json), NpgsqlDbType = NpgsqlDbType.Jsonb });

    public Task<SendingChangeStatus> SaveLimitsAsync(MembershipActor actor, Guid organization, long version, bool standard,
        int? perHour, int? perDay, CancellationToken ct) =>
        ChangeAsync("SELECT rystem_platform_sending_limits_save($1, $2, $3, $4, $5, $6, $7, $8)", actor, ct,
            new NpgsqlParameter<Guid> { TypedValue = organization }, new NpgsqlParameter<long> { TypedValue = version },
            new NpgsqlParameter<bool> { TypedValue = standard }, Optional(perHour), Optional(perDay));

    public Task<SendingChangeStatus> PauseAsync(MembershipActor actor, Guid organization, long version, string reason,
        CancellationToken ct) => ChangeAsync("SELECT rystem_platform_sending_pause($1, $2, $3, $4, $5, $6)", actor, ct,
        new NpgsqlParameter<Guid> { TypedValue = organization }, new NpgsqlParameter<long> { TypedValue = version },
        new NpgsqlParameter<string> { TypedValue = reason });

    public Task<SendingChangeStatus> ReleaseAsync(MembershipActor actor, Guid organization, long version, string reason,
        CancellationToken ct) => ChangeAsync("SELECT rystem_platform_sending_release($1, $2, $3, $4, $5, $6)", actor, ct,
        new NpgsqlParameter<Guid> { TypedValue = organization }, new NpgsqlParameter<long> { TypedValue = version },
        new NpgsqlParameter<string> { TypedValue = reason });

    private async Task<SendingChangeStatus> ChangeAsync(string sql, MembershipActor actor, CancellationToken ct,
        params NpgsqlParameter[] parameters)
    {
        await using var command = runtime.CreateCommand(sql);
        Bind(command, actor);
        command.Parameters.AddRange(parameters);
        return await command.ExecuteScalarAsync(ct) is int result ? (SendingChangeStatus)result : SendingChangeStatus.Forbidden;
    }

    private static NpgsqlParameter Optional(int? value) =>
        new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer };

    private static void Bind(NpgsqlCommand command, MembershipActor actor)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = actor.TenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = actor.AdministratorId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = actor.Version });
    }
}
