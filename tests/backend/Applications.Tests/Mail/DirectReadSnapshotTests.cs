using System.Text.Json;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>What an administrator reads about direct delivery comes from one moment: a state never runs ahead of the
/// check results or the revision shown beside it. Each test holds a read after it has its snapshot, changes the data
/// and lets it go on.</summary>
[Collection("DKIM signing")]
public sealed class DirectReadSnapshotTests : PostgresHostFixture
{
    [Fact]
    public async Task A_preflight_that_completes_while_reading_changes_neither_the_state_nor_the_checks()
    {
        await using var direct = await DirectLab.CreateAsync(ScopedConnection, schema, checkedAddress: false);
        // The row a delivery host holds while its first check is running.
        await direct.Lab.ExecuteAsync(
            "INSERT INTO email_delivery_preflights(node,address_id) SELECT 'node-1',id FROM email_direct_addresses");

        var (during, after) = await ReadAcrossAsync(direct, "rystem_platform_admin",
            $"SELECT rystem_platform_direct_read('{Guid.NewGuid()}','{Guid.NewGuid()}',0)::text", """
            UPDATE email_delivery_preflights p SET checked_at = clock_timestamp(), address_revision = a.checks_revision,
                checks_revision = s.checks_revision, passed = true
            FROM email_direct_addresses a, email_direct_settings s WHERE a.id = p.address_id
            """);

        Assert.Equal((false, 0), Address(during));
        Assert.Equal((true, 1), Address(after));
    }

    [Fact]
    public async Task A_sender_check_that_completes_while_reading_changes_neither_readiness_nor_its_time()
    {
        await using var direct = await DirectLab.CreateAsync(ScopedConnection, schema);
        await direct.Lab.ExecuteAsync("DELETE FROM email_sender_readiness");

        var (during, after) = await ReadAcrossAsync(direct, "rystem_transport_admin", $"""
            SELECT concat_ws(' ', ready, checked_at IS NOT NULL) FROM rystem_transport_readiness('{direct.Lab.TenantId}','{Guid.NewGuid()}',0)
                WHERE domain_id IS NOT NULL
            """, $$"""
            INSERT INTO email_sender_readiness(tenant_id,domain_id,missing,checked_at,checks_revision)
                SELECT '{{direct.Lab.TenantId}}','{{direct.Lab.DomainId}}','{}',clock_timestamp(),checks_revision FROM email_direct_settings
            """);

        Assert.Equal("f f", during);
        Assert.Equal("t t", after);
    }

    [Fact]
    public async Task A_policy_change_while_reading_keeps_permission_and_revision_together()
    {
        await using var direct = await DirectLab.CreateAsync(ScopedConnection, schema);
        await direct.Lab.ExecuteAsync("UPDATE email_transport_policies SET allow_direct = false");

        var (during, after) = await ReadAcrossAsync(direct, "rystem_transport_admin",
            $"SELECT concat_ws(' ', allow_direct, policy_revision) FROM rystem_transport_read('{direct.Lab.TenantId}','{Guid.NewGuid()}',0)",
            "UPDATE email_transport_policies SET allow_direct = true, revision = revision + 1");

        Assert.Equal("f 1", during);
        Assert.Equal("t 2", after);
    }

    [Fact]
    public async Task A_reservation_sees_a_pause_committed_while_it_waits_for_the_address()
    {
        await using var direct = await DirectLab.CreateAsync(ScopedConnection, schema);
        await direct.Lab.EnqueueAsync("paused", "first@example.org");
        var lease = await direct.Host.ClaimAsync([Rystem.CommunicationServices.Domains.Mail.TransportKind.Direct], CancellationToken.None);
        await using var pause = new NpgsqlConnection(ScopedConnection);
        await pause.OpenAsync();
        await using var held = await pause.BeginTransactionAsync();
        await RunAsync(pause, "UPDATE email_direct_addresses SET paused = true");

        var reserving = direct.Host.ReserveAsync(lease!.Reference, direct.Node, CancellationToken.None);
        await UntilAsync(direct, "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE '%rystem_delivery_reserve%' AND pid <> pg_backend_pid())");
        await held.CommitAsync();

        Assert.Null((await reserving)!.Route);
        Assert.Contains("no_sending_address", await direct.WaitingAsync());
    }

    private async Task<(string During, string After)> ReadAcrossAsync(DirectLab direct, string permission, string read, string change)
    {
        // The permission check runs after the statement has its snapshot and before anything else is looked at.
        await direct.Lab.ExecuteAsync($$"""
            CREATE OR REPLACE FUNCTION {{permission}}(uuid, uuid, bigint) RETURNS boolean LANGUAGE plpgsql
                AS $gate$ BEGIN PERFORM pg_advisory_xact_lock_shared(hashtext('{{schema}}'), 1); RETURN true; END $gate$
            """);
        await using var gate = new NpgsqlConnection(ScopedConnection);
        await gate.OpenAsync();
        await using var held = await gate.BeginTransactionAsync();
        await RunAsync(gate, $"SELECT pg_advisory_xact_lock(hashtext('{schema}'), 1)");
        await using var reader = new NpgsqlConnection(ScopedConnection);
        await reader.OpenAsync();
        await using var command = new NpgsqlCommand(read, reader);
        var reading = command.ExecuteScalarAsync();
        await UntilAsync(direct,
            $"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid = {reader.ProcessID} AND locktype = 'advisory' AND NOT granted)");

        await direct.Lab.ExecuteAsync(change);
        await held.CommitAsync();

        var during = (string)(await reading)!;
        return (during, (string)(await command.ExecuteScalarAsync())!);
    }

    private static async Task UntilAsync(DirectLab direct, string condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await direct.Lab.ScalarAsync<bool>(condition)) await Task.Delay(20, limit.Token);
    }

    private static (bool Usable, int Checks) Address(string json)
    {
        using var document = JsonDocument.Parse(json);
        var address = document.RootElement.GetProperty("addresses")[0];
        return (address.GetProperty("usable").GetBoolean(), address.GetProperty("checks").GetArrayLength());
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
