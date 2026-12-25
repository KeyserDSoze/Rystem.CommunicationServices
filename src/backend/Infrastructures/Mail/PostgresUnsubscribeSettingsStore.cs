using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>A platform setting, in the sign-in role like the other ones.</summary>
public sealed class PostgresUnsubscribeSettingsStore(NpgsqlDataSource dataSource) : IUnsubscribeSettingsStore
{
    public async Task<(bool Allowed, string? PublicBaseUrl)> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_platform_unsubscribe_read(@tenant,@actor,@version)::text");
        TransportSql.AddActor(command, actor);
        if (await command.ExecuteScalarAsync(ct) is not string text) return (false, null);
        using var document = JsonDocument.Parse(text);
        return (true, document.RootElement.GetProperty("publicBaseUrl").GetString());
    }

    public async Task<bool> SaveAsync(MembershipActor actor, string? publicBaseUrl, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_platform_unsubscribe_save(@tenant,@actor,@version,@address)");
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("address", NpgsqlDbType.Text, (object?)publicBaseUrl ?? DBNull.Value);
        return await command.ExecuteScalarAsync(ct) is 1;
    }
}
