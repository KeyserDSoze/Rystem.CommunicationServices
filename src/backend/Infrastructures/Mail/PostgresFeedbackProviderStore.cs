using System.Text.Json;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>In the sign-in role, like the other platform settings.</summary>
public sealed class PostgresFeedbackProviderStore(NpgsqlDataSource dataSource) : IFeedbackProviderStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<FeedbackProviderList?> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_platform_feedback_read(@tenant,@actor,@version)::text", actor);
        return await command.ExecuteScalarAsync(ct) is string text
            ? JsonSerializer.Deserialize<FeedbackProviderList>(text, Json) : null;
    }

    public async Task<DirectOutcome> SaveAsync(MembershipActor actor, IReadOnlyList<string> providers,
        IReadOnlyList<string> addresses, long expectedVersion, CancellationToken ct)
    {
        await using var command = Command(
            "SELECT rystem_platform_feedback_save(@tenant,@actor,@version,@expected,@providers,@addresses)", actor);
        command.Parameters.AddWithValue("expected", expectedVersion);
        command.Parameters.AddWithValue("providers", providers.ToArray());
        command.Parameters.AddWithValue("addresses", addresses.ToArray());
        return await command.ExecuteScalarAsync(ct) switch
        {
            0 => DirectOutcome.Success,
            2 => DirectOutcome.VersionConflict,
            5 => DirectOutcome.Invalid,
            _ => DirectOutcome.Forbidden
        };
    }

    private NpgsqlCommand Command(string sql, MembershipActor actor)
    {
        var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("version", actor.Version);
        return command;
    }
}
