using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The organization side of transport settings, in the tenant role and its scope.</summary>
public sealed class PostgresTransportConfigurationStore(TenantDatabase database) : ITransportConfigurationStore, ITransportSelector
{
    public async Task<StoredTransport?> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_transport_read(@tenant, @actor, @version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.IsDBNull(0) ? null : (TransportKind)reader.GetInt16(0), TransportSql.Relay(reader, 1),
            (ReturnPathMode)reader.GetInt16(5), reader.GetInt32(6), reader.GetInt64(7),
            new(reader.GetBoolean(8), reader.GetBoolean(9), reader.GetBoolean(10)), reader.GetInt64(11));
    }

    public async Task<TransportOutcome> SaveAsync(MembershipActor actor, TransportSave save, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT rystem_transport_save(@tenant, @actor, @version, @kind, @host, @port, @tls, @username, @secret, @key,
                @return_path, @window, @expected)
            """, scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("kind", (short)save.Selected);
        TransportSql.AddRelay(command, save.Relay, save.Credential);
        command.Parameters.AddWithValue("return_path", (short)save.ReturnPathMode);
        command.Parameters.AddWithValue("window", save.RetryWindowHours);
        command.Parameters.AddWithValue("expected", save.ExpectedRevision);
        var outcome = TransportSql.Outcome(await command.ExecuteScalarAsync(ct));
        if (outcome == TransportOutcome.Success) await scope.Transaction.CommitAsync(ct);
        return outcome;
    }

    public async Task<RelayReturnPath?> ReadReturnPathAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_transport_return_path(@tenant, @actor, @version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetBoolean(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)) : null;
    }

    public async Task<TransportOutcome> ReserveTestAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT rystem_transport_test_reserve(@tenant, @actor, @version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        var outcome = TransportSql.Outcome(await command.ExecuteScalarAsync(ct));
        if (outcome == TransportOutcome.Success) await scope.Transaction.CommitAsync(ct);
        return outcome;
    }

    public async Task<StoredRelaySecret?> ReadSecretAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_transport_secret(@tenant, @actor, @version)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? TransportSql.Secret(reader) : null;
    }

    public Task<TransportSelectionResult> SelectAsync(Guid tenantId, CancellationToken ct) => ReadSelectionAsync(tenantId, null, ct);

    public Task<TransportSelectionResult> ResolveAsync(Guid tenantId, TransportKind kind, CancellationToken ct) =>
        ReadSelectionAsync(tenantId, kind, ct);

    private async Task<TransportSelectionResult> ReadSelectionAsync(Guid tenantId, TransportKind? requested, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand("SELECT * FROM rystem_transport_selection(@tenant)",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(TransportSelectionStatus.Unavailable);
        var kind = requested ?? (reader.IsDBNull(0) ? null : (TransportKind)reader.GetInt16(0));
        var status = TransportRules.Evaluate(kind,
            new(reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7)), reader.GetBoolean(1));
        return status != TransportSelectionStatus.Selected
            ? new(status)
            : new(status, new(tenantId, kind!.Value, reader.GetInt64(4), reader.GetInt64(8), null,
                TimeSpan.FromHours(reader.GetInt32(3)), (ReturnPathMode)reader.GetInt16(2)));
    }
}

/// <summary>Platform settings, in the sign-in role; each function checks the platform administrator again.</summary>
public sealed class PostgresPlatformDeliveryStore(NpgsqlDataSource dataSource) : IPlatformDeliveryStore
{
    public async Task<(TransportOutcome Outcome, OrganizationTransportPolicy? Policy)> ReadPolicyAsync(MembershipActor actor,
        Guid organization, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT * FROM rystem_platform_transport_policy_read(@tenant, @actor, @version, @organization)");
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("organization", organization);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (TransportOutcome.Forbidden, null);
        var outcome = TransportSql.Outcome(reader.GetInt32(0));
        return outcome != TransportOutcome.Success ? (outcome, null) : (outcome, new(
            new(reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3)), reader.GetInt64(4),
            reader.IsDBNull(5) ? null : (TransportKind)reader.GetInt16(5)));
    }

    public async Task<TransportOutcome> SavePolicyAsync(MembershipActor actor, Guid organization, TransportPolicy policy,
        long expectedRevision, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT rystem_platform_transport_policy_save(@tenant, @actor, @version, @organization, @platform, @own, @direct, @expected)");
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("organization", organization);
        command.Parameters.AddWithValue("platform", policy.AllowPlatformRelay);
        command.Parameters.AddWithValue("own", policy.AllowTenantRelay);
        command.Parameters.AddWithValue("direct", policy.AllowDirect);
        command.Parameters.AddWithValue("expected", expectedRevision);
        return TransportSql.Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<PlatformRelaySettings?> ReadRelayAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT * FROM rystem_platform_relay_read(@tenant, @actor, @version)");
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(TransportSql.Relay(reader, 0), (ReturnPathMode)reader.GetInt16(4), reader.GetInt64(5))
            : null;
    }

    public async Task<TransportOutcome> SaveRelayAsync(MembershipActor actor, StoredRelay relay, ProtectedCredential? credential,
        ReturnPathMode returnPathMode, long expectedRevision, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT rystem_platform_relay_save(@tenant, @actor, @version, @host, @port, @tls, @username, @secret, @key,
                @return_path, @expected)
            """);
        TransportSql.AddActor(command, actor);
        TransportSql.AddRelay(command, relay, credential);
        command.Parameters.AddWithValue("return_path", (short)returnPathMode);
        command.Parameters.AddWithValue("expected", expectedRevision);
        return TransportSql.Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<TransportOutcome> ReserveRelayTestAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT rystem_platform_relay_test_reserve(@tenant, @actor, @version)");
        TransportSql.AddActor(command, actor);
        return TransportSql.Outcome(await command.ExecuteScalarAsync(ct));
    }

    public async Task<StoredRelaySecret?> ReadRelaySecretAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT * FROM rystem_platform_relay_secret(@tenant, @actor, @version)");
        TransportSql.AddActor(command, actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? TransportSql.Secret(reader) : null;
    }
}

internal static class TransportSql
{
    internal static void AddActor(NpgsqlCommand command, MembershipActor actor)
    {
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("version", actor.Version);
    }

    internal static void AddRelay(NpgsqlCommand command, StoredRelay? relay, ProtectedCredential? credential)
    {
        void Add(string name, NpgsqlDbType type, object? value) =>
            command.Parameters.AddWithValue(name, type, value ?? DBNull.Value);
        Add("host", NpgsqlDbType.Text, relay?.Host);
        Add("port", NpgsqlDbType.Integer, relay?.Port);
        Add("tls", NpgsqlDbType.Smallint, relay is null ? null : (short)relay.Tls);
        Add("username", NpgsqlDbType.Text, relay?.Username);
        Add("secret", NpgsqlDbType.Bytea, credential?.Envelope);
        Add("key", NpgsqlDbType.Text, credential?.KeyId);
    }

    internal static StoredRelay? Relay(NpgsqlDataReader reader, int start) => reader.IsDBNull(start)
        ? null
        : new(reader.GetString(start), reader.GetInt32(start + 1), (RelayTlsMode)reader.GetInt16(start + 2),
            reader.GetString(start + 3));

    internal static StoredRelaySecret Secret(NpgsqlDataReader reader) =>
        new(Relay(reader, 0)!, new(reader.GetString(5), reader.GetFieldValue<byte[]>(4)), reader.GetInt64(6));

    internal static TransportOutcome Outcome(object? status) => status switch
    {
        0 => TransportOutcome.Success,
        2 => TransportOutcome.VersionConflict,
        3 => TransportOutcome.NotAllowed,
        4 => TransportOutcome.RelayRequired,
        5 => TransportOutcome.Invalid,
        6 => TransportOutcome.PasswordRequired,
        7 => TransportOutcome.NotFound,
        8 => TransportOutcome.Throttled,
        9 => TransportOutcome.ReturnPathUnavailable,
        _ => TransportOutcome.Forbidden
    };
}
