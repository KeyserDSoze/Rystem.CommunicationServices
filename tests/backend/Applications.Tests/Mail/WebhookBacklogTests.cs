using System.Text.Json;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Xunit;
using Xunit.Abstractions;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>What one organization has waiting costs the others nothing (003-FR-014). The bound is on the pages of the
/// waiting deliveries a call reads, not on its time, so that it says the same on every machine.</summary>
[Collection("DKIM signing")]
public sealed class WebhookBacklogTests(ITestOutputHelper output) : PostgresHostFixture
{
    private const int Waiting = 50_000, Pages = 1_000;
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task What_waits_or_may_not_be_sent_yet_is_not_read_by_a_claim_or_by_the_backlog_count()
    {
        await using var hooks = await WebhookLab.CreateAsync(ScopedConnection, schema);
        // One organization with retries an hour away, live and replayed, and a backlog behind a webhook not active.
        var (failing, _) = await hooks.EndpointAsync();
        var (replaying, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/b");
        var (pending, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/c", activate: false);
        var other = await hooks.OtherOrganizationAsync();
        await hooks.EndpointAsync(actor: other);
        await hooks.EndpointAsync($"https://{WebhookLab.Public}/b", actor: other);
        await SeedAsync(hooks, failing, "+interval '1 hour'", replayed: false);
        await SeedAsync(hooks, replaying, "+interval '1 hour'", replayed: true);
        await SeedAsync(hooks, pending, "-interval '1 hour'", replayed: false);
        await hooks.Lab.ExecuteAsync("ANALYZE email_webhook_deliveries");
        await using var connection = await hooks.Lab.Source.OpenConnectionAsync(Ct);
        // The first call of a session also reads the catalog.
        await RunAsync(connection, "SELECT count(*) FROM rystem_webhook_claim(60,4)");
        // A session plans for the values of a call at first and may keep one plan for all later.
        foreach (var plan in new[] { "force_custom_plan", "force_generic_plan" })
        {
            await RunAsync(connection, $"SET plan_cache_mode = {plan}");
            await hooks.Lab.ExecuteAsync("UPDATE email_webhook_deliveries SET state='succeeded', lease_token=NULL, "
                + "lease_until=NULL WHERE state='in_progress'");
            for (var i = 0; i < 4; i++) await hooks.EventAsync(tenant: other.TenantId);
            await hooks.EventAsync();
            Assert.Equal(WebhookOutcome.Done, await hooks.Service.TestAsync(hooks.Actor, pending, Ct));

            var claim = await ExplainAsync(connection, "SELECT * FROM rystem_webhook_claim(60,32)");
            var backlog = await ExplainAsync(connection, "SELECT rystem_webhook_backlog()");

            output.WriteLine($"{plan}: claim {claim.Pages} pages, {claim.Milliseconds} ms; "
                + $"backlog {backlog.Pages} pages, {backlog.Milliseconds} ms");
            // Four for each healthy webhook, the new event of the two active ones and the test of the pending one.
            Assert.Equal(11, claim.Rows);
            Assert.Equal("webhook.test", await hooks.Lab.ScalarAsync<string>("SELECT string_agg(event_type,',') "
                + $"FROM email_webhook_deliveries WHERE endpoint_id='{pending}' AND state='in_progress'"));
            Assert.True(claim.Pages < Pages, $"A claim read {claim.Pages} pages ({plan}).");
            Assert.True(backlog.Pages < Pages, $"The backlog count read {backlog.Pages} pages ({plan}).");
        }
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static Task SeedAsync(WebhookLab hooks, Guid endpoint, string due, bool replayed) => hooks.Lab.ExecuteAsync($"""
        INSERT INTO email_webhook_deliveries(tenant_id,endpoint_id,event_id,event_type,occurred_at,attempts,
            next_attempt_at,replay_id)
        SELECT '{hooks.Lab.TenantId}','{endpoint}',gen_random_uuid(),'email.relayed',clock_timestamp(),1,
            clock_timestamp(){due},{(replayed ? $"'{Guid.NewGuid()}'::uuid" : "NULL")} FROM generate_series(1,{Waiting})
        """);

    private static async Task<(long Pages, long Rows, double Milliseconds)> ExplainAsync(NpgsqlConnection connection, string sql)
    {
        // Within one transaction, so that the counters are those of this call alone.
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var before = await FetchedAsync(connection);
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + sql, connection, transaction);
        using var document = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(Ct))!);
        var pages = await FetchedAsync(connection) - before;
        await transaction.CommitAsync(Ct);
        return (pages, (long)document.RootElement[0].GetProperty("Plan").GetProperty("Actual Rows").GetDouble(),
            document.RootElement[0].GetProperty("Execution Time").GetDouble());
    }

    /// <summary>Pages of the deliveries and of their indexes asked for. What the server reads of its own catalog to
    /// plan a call depends on whatever else it is doing, and is not counted.</summary>
    private static async Task<long> FetchedAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT sum(pg_stat_get_xact_blocks_fetched(r.id))::bigint FROM (
                SELECT 'email_webhook_deliveries'::regclass::oid AS id
                UNION ALL SELECT indexrelid FROM pg_index WHERE indrelid='email_webhook_deliveries'::regclass) r
            """, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
