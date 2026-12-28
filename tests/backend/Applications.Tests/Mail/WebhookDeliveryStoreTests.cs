using Rystem.CommunicationServices.Business.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Which deliveries exist, who is claimed next, and what an answer changes (003-FR-012 to FR-016, FR-021,
/// 003-AC-05, 003-AC-11).</summary>
[Collection("DKIM signing")]
public sealed class WebhookDeliveryStoreTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    private Task<WebhookLab> LabAsync() => WebhookLab.CreateAsync(ScopedConnection, schema);

    private static Task<IReadOnlyList<ClaimedWebhook>> ClaimAsync(WebhookLab hooks, int limit = 100) =>
        hooks.Deliveries.ClaimAsync(Lease, limit, Ct);

    private static Task<WebhookRecorded> AnswerAsync(WebhookLab hooks, ClaimedWebhook claimed, int status,
        TimeSpan? next = null) => hooks.Deliveries.CompleteAsync(claimed, status, TimeSpan.FromMilliseconds(12),
        status is >= 200 and < 300 ? null : WebhookFailure.Status, next, Ct);

    [Fact]
    public async Task An_event_goes_to_the_active_endpoints_that_asked_for_its_type()
    {
        await using var hooks = await LabAsync();
        await hooks.EventAsync();
        var (all, _) = await hooks.EndpointAsync();
        var (bounces, _) = await hooks.EndpointAsync(types: ["email.bounced"]);
        var (pending, _) = await hooks.EndpointAsync(activate: false);
        Assert.Equal(0, await hooks.CountAsync("true"));

        await hooks.EventAsync("email.relayed");
        await hooks.EventAsync("email.bounced");

        Assert.Equal(2, await hooks.CountAsync($"endpoint_id='{all}'"));
        Assert.Equal("email.bounced", await hooks.Lab.ScalarAsync<string>(
            $"SELECT string_agg(event_type, ',') FROM email_webhook_deliveries WHERE endpoint_id='{bounces}'"));
        Assert.Equal(0, await hooks.CountAsync($"endpoint_id='{pending}'"));
        Assert.Equal(1, await hooks.Lab.ScalarAsync<long>($"SELECT count(*) FROM email_events WHERE id IN "
            + $"(SELECT event_id FROM email_webhook_deliveries WHERE endpoint_id='{bounces}')"));
    }

    [Fact]
    public async Task Nothing_about_webhooks_stops_an_event_from_being_recorded()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        // A backlog, a disabled endpoint and one being changed: the producer's transaction commits.
        for (var i = 0; i < 40; i++) await hooks.EventAsync();
        await using var connection = await hooks.Lab.Source.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var hold = new Npgsql.NpgsqlCommand($"SELECT 1 FROM email_webhook_endpoints WHERE id='{id}' FOR UPDATE",
            connection, transaction))
            await hold.ExecuteNonQueryAsync(Ct);

        await hooks.EventAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(41, await hooks.CountAsync("true"));
    }

    [Fact]
    public async Task At_most_four_go_to_one_endpoint_at_once_also_across_replicas()
    {
        await using var hooks = await LabAsync();
        var (first, _) = await hooks.EndpointAsync();
        var (second, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/b");
        for (var i = 0; i < 10; i++) await hooks.EventAsync();

        var claims = await Task.WhenAll(ClaimAsync(hooks), ClaimAsync(hooks), ClaimAsync(hooks));

        var claimed = claims.SelectMany(x => x).ToArray();
        Assert.Equal(8, claimed.Length);
        Assert.Equal(8, claimed.Select(x => x.DeliveryId).Distinct().Count());
        Assert.Equal(4, claimed.Count(x => x.EndpointId == first));
        Assert.Equal(4, claimed.Count(x => x.EndpointId == second));
        Assert.Empty(await ClaimAsync(hooks));
        await AnswerAsync(hooks, claimed.First(x => x.EndpointId == first), 204);
        Assert.Equal(first, Assert.Single(await ClaimAsync(hooks)).EndpointId);
    }

    [Fact]
    public async Task A_backlog_of_one_organization_does_not_delay_another()
    {
        await using var hooks = await LabAsync();
        var (busy, _) = await hooks.EndpointAsync();
        var (busier, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/b");
        var other = await hooks.OtherOrganizationAsync();
        var (quiet, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/c", actor: other);
        for (var i = 0; i < 30; i++) await hooks.EventAsync();
        await hooks.EventAsync(tenant: other.TenantId);

        var claimed = await ClaimAsync(hooks, 2);

        Assert.Contains(claimed, x => x.EndpointId == quiet);
        Assert.Contains(claimed, x => x.EndpointId == busy || x.EndpointId == busier);
        // The organization with most in flight waits its turn, however old what it has waiting is.
        await AnswerAsync(hooks, claimed.Single(x => x.EndpointId == quiet), 204);
        await hooks.EventAsync(tenant: other.TenantId);
        Assert.Equal(quiet, Assert.Single(await ClaimAsync(hooks, 1)).EndpointId);
    }

    [Fact]
    public async Task Nothing_of_a_suspended_organization_is_sent_or_counted_until_it_is_active_again()
    {
        await using var hooks = await LabAsync();
        var (suspended, _) = await hooks.EndpointAsync();
        var other = await hooks.OtherOrganizationAsync();
        var (quiet, _) = await hooks.EndpointAsync(actor: other);
        for (var i = 0; i < 6; i++) await hooks.EventAsync();
        // Some are on their way when the organization is suspended.
        Assert.Equal(2, (await ClaimAsync(hooks, 2)).Count);
        await hooks.EventAsync(tenant: other.TenantId);
        Task SetAsync(bool active) => hooks.Lab.ExecuteAsync($"UPDATE tenants SET active={active} WHERE id='{hooks.Lab.TenantId}'");
        await SetAsync(false);

        Assert.Equal(1, await hooks.Deliveries.BacklogAsync(Ct));
        Assert.Equal(quiet, Assert.Single(await ClaimAsync(hooks)).EndpointId);

        await SetAsync(true);
        // Two more of the four one webhook is sent at once.
        Assert.Equal([suspended, suspended], (await ClaimAsync(hooks)).Select(x => x.EndpointId));
    }

    [Fact]
    public async Task A_lease_that_ends_is_claimed_again_and_the_late_answer_is_ignored()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        var first = Assert.Single(await ClaimAsync(hooks));
        Assert.Equal(1, first.Attempt);
        Assert.Empty(await ClaimAsync(hooks));

        await hooks.Lab.ExecuteAsync("UPDATE email_webhook_deliveries SET lease_until=clock_timestamp()");
        var second = Assert.Single(await ClaimAsync(hooks));

        Assert.Equal((first.DeliveryId, 2), (second.DeliveryId, second.Attempt));
        Assert.Equal(first.EventId, second.EventId);
        Assert.Equal(WebhookRecorded.LeaseLost, await AnswerAsync(hooks, first, 204));
        Assert.Equal("in_progress", await hooks.StatesAsync(id));
        Assert.Equal(WebhookRecorded.Recorded, await AnswerAsync(hooks, second, 204));
        Assert.Equal("succeeded", await hooks.StatesAsync(id));
        Assert.NotNull((await hooks.ReadAsync(id)).LastSuccessAt);
    }

    [Fact]
    public async Task A_failure_waits_for_its_next_attempt_and_the_tenth_is_the_last()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            var claimed = Assert.Single(await ClaimAsync(hooks));
            Assert.Equal(attempt, claimed.Attempt);
            await AnswerAsync(hooks, claimed, 500, attempt < 10 ? TimeSpan.FromHours(1) : null);
            Assert.Empty(await ClaimAsync(hooks));
            await hooks.Lab.ExecuteAsync("UPDATE email_webhook_deliveries SET next_attempt_at=clock_timestamp() WHERE state='pending'");
        }

        Assert.Equal("failed", await hooks.StatesAsync(id));
        var listed = Assert.Single(await hooks.Endpoints.DeliveriesAsync(hooks.Actor, id, "failed", null, 10, Ct));
        Assert.Equal(10, listed.History.Count);
        Assert.Equal(Enumerable.Range(1, 10), listed.History.Select(x => x.Number));
        Assert.All(listed.History, x => Assert.Equal((500, "status", 12), (x.StatusCode, x.Failure, x.DurationMs)));
        Assert.NotNull(listed.CompletedAt);
        Assert.Null(listed.NextAttemptAt);
        var endpoint = await hooks.ReadAsync(id);
        Assert.Equal(("active", "status", 500), (endpoint.State, endpoint.LastFailure, endpoint.LastStatus));
        Assert.NotNull(endpoint.FailingSince);
    }

    [Fact]
    public async Task A_lease_lost_at_the_last_attempt_ends_as_failed()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        await ClaimAsync(hooks);
        await hooks.Lab.ExecuteAsync("UPDATE email_webhook_deliveries SET attempts=10, lease_until=clock_timestamp()");

        Assert.Empty(await ClaimAsync(hooks));

        Assert.Equal("failed", await hooks.StatesAsync(id));
    }

    [Fact]
    public async Task A_410_disables_the_endpoint_cancels_what_waits_and_is_audited_without_a_person()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        for (var i = 0; i < 6; i++) await hooks.EventAsync();
        var claimed = await ClaimAsync(hooks);
        Assert.Equal(4, claimed.Count);

        Assert.Equal(WebhookRecorded.EndpointDisabled, await AnswerAsync(hooks, claimed[0], 410));

        var endpoint = await hooks.ReadAsync(id);
        Assert.Equal(("disabled", "gone", 2L, 0L), (endpoint.State, endpoint.DisabledReason, endpoint.Version, endpoint.Waiting));
        Assert.Equal("failed", await hooks.Lab.ScalarAsync<string>(
            $"SELECT state FROM email_webhook_deliveries WHERE id='{claimed[0].DeliveryId}'"));
        Assert.Equal(5, await hooks.CountAsync("state='cancelled'"));
        Assert.Equal(WebhookRecorded.LeaseLost, await AnswerAsync(hooks, claimed[1], 204));
        Assert.Equal("webhook.disabled_automatically", await hooks.Lab.ScalarAsync<string>(
            "SELECT action FROM organization_audit WHERE actor_administrator_id IS NULL"));
        await hooks.EventAsync();
        Assert.Equal(6, await hooks.CountAsync("true"));
    }

    [Fact]
    public async Task Failing_for_five_days_without_a_success_disables_and_a_success_starts_over()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        async Task<WebhookRecorded> EventAnsweredAsync(int status)
        {
            await hooks.EventAsync();
            var claimed = Assert.Single(await ClaimAsync(hooks));
            return await AnswerAsync(hooks, claimed, status);
        }
        Task AgeAsync(string age) => hooks.Lab.ExecuteAsync(
            $"UPDATE email_webhook_endpoints SET failing_since=failing_since - interval '{age}'");

        await EventAnsweredAsync(500);
        await AgeAsync("121 hours");
        await EventAnsweredAsync(200);
        Assert.Null((await hooks.ReadAsync(id)).FailingSince);

        await EventAnsweredAsync(500);
        await AgeAsync("119 hours");
        Assert.Equal(WebhookRecorded.Recorded, await EventAnsweredAsync(500));
        await AgeAsync("2 hours");
        Assert.Equal(WebhookRecorded.EndpointDisabled, await EventAnsweredAsync(500));
        Assert.Equal(("disabled", "failing"), ((await hooks.ReadAsync(id)).State, (await hooks.ReadAsync(id)).DisabledReason));
    }

    [Fact]
    public async Task Only_a_successful_test_of_the_current_url_activates_an_endpoint()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync(activate: false);
        async Task<ClaimedWebhook> TestAsync()
        {
            Assert.Equal(WebhookOutcome.Done, await hooks.Service.TestAsync(hooks.Actor, id, Ct));
            return Assert.Single(await ClaimAsync(hooks));
        }

        var refused = await TestAsync();
        Assert.Equal("webhook.test", refused.Type);
        Assert.Null(refused.Event);
        await AnswerAsync(hooks, refused, 404);
        var still = await hooks.ReadAsync(id);
        Assert.Equal(("pending", null), (still.State, still.FailingSince));
        Assert.Equal("failed", await hooks.StatesAsync(id));

        var slow = await TestAsync();
        Assert.True((await hooks.ReadAsync(id)).Testing);
        await hooks.Service.UpdateAsync(hooks.Actor, id, new($"https://{WebhookLab.Public}/other", null, false), 1, Ct);
        Assert.Equal(WebhookRecorded.LeaseLost, await AnswerAsync(hooks, slow, 204));
        Assert.Equal("pending", (await hooks.ReadAsync(id)).State);

        await AnswerAsync(hooks, await TestAsync(), 204);
        Assert.Equal("active", (await hooks.ReadAsync(id)).State);
    }

    [Fact]
    public async Task Events_and_attempts_go_after_30_days_and_what_lost_its_event_is_not_sent()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        var claimed = Assert.Single(await ClaimAsync(hooks));
        await AnswerAsync(hooks, claimed, 500, TimeSpan.FromSeconds(5));
        await hooks.EventAsync("email.bounced");
        await hooks.Lab.ExecuteAsync("UPDATE email_webhook_deliveries SET created_at=created_at - interval '721 hours', "
            + "next_attempt_at=clock_timestamp() WHERE event_type='email.relayed'");
        await hooks.Lab.ExecuteAsync("DELETE FROM email_events WHERE type='email.bounced'");

        await hooks.Lab.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.Empty(await ClaimAsync(hooks));

        Assert.Equal("cancelled", await hooks.StatesAsync(id));
        Assert.Equal(0, await hooks.Lab.ScalarAsync<long>("SELECT count(*) FROM email_webhook_attempts"));
    }

    [Fact]
    public async Task One_run_of_retention_removes_far_more_than_a_batch_of_old_deliveries()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.Lab.ExecuteAsync($"""
            WITH old AS (
                INSERT INTO email_webhook_deliveries(tenant_id,endpoint_id,event_id,event_type,occurred_at,state,attempts,
                    created_at)
                SELECT '{hooks.Lab.TenantId}','{id}',gen_random_uuid(),'email.relayed',clock_timestamp(),'succeeded',1,
                    clock_timestamp() - interval '721 hours' FROM generate_series(1,25000)
                RETURNING tenant_id,id)
            INSERT INTO email_webhook_attempts(tenant_id,delivery_id,number,status_code,duration_ms)
            SELECT tenant_id,id,1,204,1 FROM old
            """);

        await hooks.Lab.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");

        Assert.Equal((0L, 0L), (await hooks.CountAsync("true"),
            await hooks.Lab.ScalarAsync<long>("SELECT count(*) FROM email_webhook_attempts")));
    }

    [Fact]
    public async Task The_backlog_counts_what_is_due_and_nothing_else()
    {
        await using var hooks = await LabAsync();
        await hooks.EndpointAsync();
        var (off, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/b");
        for (var i = 0; i < 6; i++) await hooks.EventAsync();
        await hooks.Service.SetEnabledAsync(hooks.Actor, off, false, 1, Ct);
        Assert.Equal(6, await hooks.Deliveries.BacklogAsync(Ct));

        var claimed = await ClaimAsync(hooks);
        await AnswerAsync(hooks, claimed[0], 204);
        await AnswerAsync(hooks, claimed[1], 500, TimeSpan.FromHours(1));

        Assert.Equal(4, await hooks.Deliveries.BacklogAsync(Ct));
    }
}
