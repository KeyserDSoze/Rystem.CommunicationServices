using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Platform settings of direct delivery, in the sign-in role; each function checks the platform
/// administrator again.</summary>
public sealed class PostgresDirectPlatformStore(NpgsqlDataSource dataSource) : IDirectPlatformStore
{
    public async Task<JsonElement?> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_platform_direct_read(@tenant,@actor,@version)::text", actor);
        return await command.ExecuteScalarAsync(ct) is string text ? JsonSerializer.Deserialize<JsonElement>(text) : null;
    }

    public async Task<DirectOutcome> SaveSettingsAsync(MembershipActor actor, DirectSettings settings, long expectedRevision,
        CancellationToken ct)
    {
        await using var command = Command("""
            SELECT rystem_platform_direct_settings_save(@tenant,@actor,@version,@expected,@bounce,@spf,@label,@probes,
                @blocklists,@destination_sessions,@destination_minute,@address_sessions,@tenant_concurrent,@tenant_minute,@caps)
            """, actor);
        command.Parameters.AddWithValue("expected", expectedRevision);
        command.Parameters.AddWithValue("bounce", NpgsqlDbType.Text, (object?)settings.BounceHost ?? DBNull.Value);
        command.Parameters.AddWithValue("spf", NpgsqlDbType.Text, (object?)settings.SpfInclude ?? DBNull.Value);
        command.Parameters.AddWithValue("label", settings.ReturnPathLabel);
        command.Parameters.AddWithValue("probes", settings.ProbeDomains.ToArray());
        command.Parameters.AddWithValue("blocklists", settings.Blocklists.ToArray());
        command.Parameters.AddWithValue("destination_sessions", settings.Limits.DestinationSessions);
        command.Parameters.AddWithValue("destination_minute", settings.Limits.DestinationPerMinute);
        command.Parameters.AddWithValue("address_sessions", settings.Limits.AddressSessions);
        command.Parameters.AddWithValue("tenant_concurrent", settings.Limits.TenantConcurrent);
        command.Parameters.AddWithValue("tenant_minute", settings.Limits.TenantPerMinute);
        command.Parameters.AddWithValue("caps", settings.WarmupCaps.ToArray());
        return Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<DirectOutcome> EnableAsync(MembershipActor actor, bool enabled, long expectedRevision, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_platform_direct_enable(@tenant,@actor,@version,@expected,@enabled)", actor);
        command.Parameters.AddWithValue("expected", expectedRevision);
        command.Parameters.AddWithValue("enabled", enabled);
        return Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<DirectOutcome> SaveAddressAsync(MembershipActor actor, DirectAddress address, CancellationToken ct)
    {
        await using var command = Command("""
            SELECT rystem_platform_direct_address_save(@tenant,@actor,@version,@id,@public,@local,@ehlo,@enabled,@paused,
                @static,@warmup,@expected)
            """, actor);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, (object?)address.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("public", address.PublicAddress);
        command.Parameters.AddWithValue("local", address.LocalAddress);
        command.Parameters.AddWithValue("ehlo", address.EhloName);
        command.Parameters.AddWithValue("enabled", address.Enabled);
        command.Parameters.AddWithValue("paused", address.Paused);
        command.Parameters.AddWithValue("static", address.StaticConfirmed);
        command.Parameters.AddWithValue("warmup", address.Warmup);
        command.Parameters.AddWithValue("expected", address.ExpectedRevision);
        return Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<DirectOutcome> RequestPreflightAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_platform_direct_preflight_request(@tenant,@actor,@version)", actor);
        return Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<(DirectOutcome Outcome, bool Paused)> PauseAsync(MembershipActor actor, Guid organization, bool? paused,
        CancellationToken ct)
    {
        await using var command = Command(
            "SELECT * FROM rystem_platform_direct_pause(@tenant,@actor,@version,@organization,@paused)", actor);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("paused", NpgsqlDbType.Boolean, (object?)paused ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (Outcome(reader.GetInt32(0)), reader.GetBoolean(1)) : (DirectOutcome.Forbidden, false);
    }

    private NpgsqlCommand Command(string sql, MembershipActor actor)
    {
        var command = dataSource.CreateCommand(sql);
        TransportSql.AddActor(command, actor);
        return command;
    }

    private static DirectOutcome Outcome(object? status) => status switch
    {
        0 => DirectOutcome.Success,
        2 => DirectOutcome.VersionConflict,
        5 => DirectOutcome.Invalid,
        7 => DirectOutcome.NotFound,
        9 => DirectOutcome.PreflightRequired,
        _ => DirectOutcome.Forbidden
    };
}
