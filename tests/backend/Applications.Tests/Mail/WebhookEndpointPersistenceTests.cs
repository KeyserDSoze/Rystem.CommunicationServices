using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Endpoints of an organization: the limit of five, versions, secrets that are stored encrypted and kept
/// for the overlap, isolation and audit (003-FR-006 to FR-009, FR-011, 003-AC-06 to AC-08).</summary>
[Collection("DKIM signing")]
public sealed class WebhookEndpointPersistenceTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private Task<WebhookLab> LabAsync(bool lab = false) => WebhookLab.CreateAsync(ScopedConnection, schema, lab);

    private static Task<string> Audit(WebhookLab hooks) => hooks.Lab.ScalarAsync<string>(
        $"SELECT string_agg(action || CASE WHEN actor_administrator_id IS NULL THEN ' (platform)' ELSE '' END, ',' ORDER BY occurred_at,id) "
        + $"FROM organization_audit WHERE tenant_id='{hooks.Lab.TenantId}' AND action LIKE 'webhook.%'");

    [Fact]
    public async Task An_organization_has_at_most_five_pending_endpoints_and_their_secrets_are_shown_once()
    {
        await using var hooks = await LabAsync();
        var secrets = new List<string>();
        for (var i = 0; i < 5; i++) secrets.Add((await hooks.EndpointAsync($"https://{WebhookLab.Public}/{i}", activate: false)).Secret);

        var sixth = await hooks.Service.CreateAsync(hooks.Actor, new($"https://{WebhookLab.Public}/6", null, false), Ct);
        var listed = await hooks.Endpoints.ListAsync(hooks.Actor, Ct);

        Assert.Equal((WebhookOutcome.Limit, null), (sixth.Outcome, sixth.Secret));
        Assert.Equal(5, listed.Count);
        Assert.All(listed, x => Assert.Equal(("pending", 1L, null, false), (x.State, x.Version, x.Types, x.IncludeRecipient)));
        Assert.Equal(5, secrets.Distinct().Count());
        Assert.All(secrets, x => Assert.Equal(32, WebhookSignature.ParseSecret(x)!.Length));
        var stored = await hooks.Lab.ScalarAsync<string>(
            "SELECT string_agg(encode(secret_envelope,'base64') || ' ' || secret_key_id, ' ') FROM email_webhook_endpoints");
        Assert.All(secrets, x => Assert.DoesNotContain(x["whsec_".Length..], stored, StringComparison.Ordinal));
        Assert.Equal(string.Join(',', Enumerable.Repeat("webhook.created", 5)), await Audit(hooks));
    }

    [Fact]
    public async Task A_change_needs_the_version_that_was_read_and_a_new_url_needs_a_test_again()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();

        Assert.Equal(WebhookOutcome.Conflict, await hooks.Service.UpdateAsync(hooks.Actor, id,
            new($"https://{WebhookLab.Public}/a", ["email.bounced"], true), 9, Ct));
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.UpdateAsync(hooks.Actor, id,
            new($"https://{WebhookLab.Public}/a", ["email.bounced"], true), 1, Ct));
        var kept = await hooks.ReadAsync(id);
        Assert.Equal(("active", 2L, true), (kept.State, kept.Version, kept.IncludeRecipient));
        Assert.Equal(["email.bounced"], kept.Types!);

        Assert.Equal(WebhookOutcome.Done, await hooks.Service.UpdateAsync(hooks.Actor, id,
            new($"https://{WebhookLab.Public}/b", null, false), 2, Ct));
        var moved = await hooks.ReadAsync(id);
        Assert.Equal(("pending", 3L, $"https://{WebhookLab.Public}/b"), (moved.State, moved.Version, moved.Url));
        Assert.Equal("webhook.created,webhook.updated,webhook.updated", await Audit(hooks));
    }

    [Fact]
    public async Task Disabling_cancels_what_waits_and_enabling_needs_a_test_again()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        Assert.Equal(1, (await hooks.ReadAsync(id)).Waiting);

        Assert.Equal(WebhookOutcome.Done, await hooks.Service.SetEnabledAsync(hooks.Actor, id, false, 1, Ct));
        var disabled = await hooks.ReadAsync(id);
        Assert.Equal(("disabled", "administrator", 0L), (disabled.State, disabled.DisabledReason, disabled.Waiting));
        Assert.Equal("cancelled", await hooks.StatesAsync(id));
        await hooks.EventAsync();
        Assert.Equal(1, await hooks.CountAsync("true"));
        Assert.Equal(WebhookOutcome.Inactive, await hooks.Service.TestAsync(hooks.Actor, id, Ct));

        Assert.Equal(WebhookOutcome.Conflict, await hooks.Service.SetEnabledAsync(hooks.Actor, id, true, 1, Ct));
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.SetEnabledAsync(hooks.Actor, id, true, 2, Ct));
        var enabled = await hooks.ReadAsync(id);
        Assert.Equal(("pending", null, 3L), (enabled.State, enabled.DisabledReason, enabled.Version));
        Assert.Equal("webhook.created,webhook.disabled,webhook.enabled", await Audit(hooks));
    }

    [Fact]
    public async Task At_most_two_secrets_sign_and_the_replaced_one_only_for_its_overlap()
    {
        await using var hooks = await LabAsync();
        var (id, first) = await hooks.EndpointAsync();
        async Task<string[]> SigningAsync()
        {
            await hooks.EventAsync();
            var claimed = Assert.Single(await hooks.Deliveries.ClaimAsync(TimeSpan.FromSeconds(60), 10, Ct));
            await hooks.Deliveries.CompleteAsync(claimed, 204, TimeSpan.Zero, null, null, Ct);
            return claimed.Secrets.Select(x => WebhookSignature.SecretText(hooks.Protector.Unprotect(
                new(claimed.TenantId, claimed.EndpointId, x.SecretId), x.Value))).ToArray();
        }
        Assert.Equal([first], await SigningAsync());

        var second = await hooks.Service.RotateAsync(hooks.Actor, id, 24, 1, Ct);
        Assert.Equal(WebhookOutcome.Done, second.Outcome);
        Assert.NotEqual(first, second.Secret);
        Assert.Equal([second.Secret!, first], await SigningAsync());
        var expires = (await hooks.ReadAsync(id)).PreviousSecretExpiresAt!.Value;
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromHours(23), TimeSpan.FromHours(25));

        var third = await hooks.Service.RotateAsync(hooks.Actor, id, 1, 2, Ct);
        Assert.Equal([third.Secret!, second.Secret!], await SigningAsync());
        await hooks.Lab.ExecuteAsync("UPDATE email_webhook_endpoints SET previous_expires_at=clock_timestamp()");
        Assert.Equal([third.Secret!], await SigningAsync());
        Assert.Null((await hooks.ReadAsync(id)).PreviousSecretExpiresAt);
        await hooks.Lab.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.Equal(0, await hooks.Lab.ScalarAsync<long>(
            "SELECT count(*) FROM email_webhook_endpoints WHERE previous_secret_envelope IS NOT NULL"));

        var revoked = await hooks.Service.RotateAsync(hooks.Actor, id, 0, 3, Ct);
        Assert.Equal([revoked.Secret!], await SigningAsync());
        Assert.Equal(WebhookOutcome.Invalid, (await hooks.Service.RotateAsync(hooks.Actor, id, 169, 4, Ct)).Outcome);
        Assert.Equal(WebhookOutcome.Invalid, (await hooks.Service.RotateAsync(hooks.Actor, id, -1, 4, Ct)).Outcome);
        Assert.Equal(WebhookOutcome.Conflict, (await hooks.Service.RotateAsync(hooks.Actor, id, 1, 3, Ct)).Outcome);
        Assert.Equal("webhook.created,webhook.secret_rotated,webhook.secret_rotated,webhook.secret_rotated", await Audit(hooks));
    }

    [Fact]
    public async Task Deleting_removes_the_endpoint_with_its_deliveries_and_attempts()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        var claimed = Assert.Single(await hooks.Deliveries.ClaimAsync(TimeSpan.FromSeconds(60), 10, Ct));
        await hooks.Deliveries.CompleteAsync(claimed, 500, TimeSpan.Zero, WebhookFailure.Status, TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(WebhookOutcome.Conflict, await hooks.Service.DeleteAsync(hooks.Actor, id, 2, Ct));
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.DeleteAsync(hooks.Actor, id, 1, Ct));

        Assert.Empty(await hooks.Endpoints.ListAsync(hooks.Actor, Ct));
        Assert.Equal(0, await hooks.CountAsync("true"));
        Assert.Equal(0, await hooks.Lab.ScalarAsync<long>("SELECT count(*) FROM email_webhook_attempts"));
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.DeleteAsync(hooks.Actor, id, 1, Ct));
        Assert.Equal("webhook.created,webhook.deleted", await Audit(hooks));
    }

    [Fact]
    public async Task Another_organization_sees_nothing_and_changes_nothing()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        var delivery = await hooks.Lab.ScalarAsync<Guid>("SELECT id FROM email_webhook_deliveries");
        var other = await hooks.OtherOrganizationAsync();

        Assert.Empty(await hooks.Endpoints.ListAsync(other, Ct));
        Assert.Empty(await hooks.Endpoints.DeliveriesAsync(other, id, null, null, 50, Ct));
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.UpdateAsync(other, id, new($"https://{WebhookLab.Public}/x", null, false), 1, Ct));
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.SetEnabledAsync(other, id, false, 1, Ct));
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.DeleteAsync(other, id, 1, Ct));
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.TestAsync(other, id, Ct));
        Assert.Equal(WebhookOutcome.NotFound, (await hooks.Service.RotateAsync(other, id, 1, 1, Ct)).Outcome);
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.RedeliverAsync(other, id, delivery, Ct));
        Assert.Equal(WebhookOutcome.NotFound, (await hooks.Service.ReplayAsync(other, id,
            DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), null, Ct)).Outcome);
        // Someone whose session no longer stands does nothing, anywhere.
        var stale = hooks.Actor with { Version = 7 };
        Assert.Empty(await hooks.Endpoints.ListAsync(stale, Ct));
        Assert.Equal(WebhookOutcome.Forbidden, await hooks.Service.DeleteAsync(stale, id, 1, Ct));
        Assert.Equal(("active", 1L), ((await hooks.ReadAsync(id)).State, (await hooks.ReadAsync(id)).Version));
        Assert.Equal("webhook.created", await Audit(hooks));
    }

    [Theory]
    [InlineData("http://hooks.example.com/a")]
    [InlineData("https://127.0.0.1/a")]
    [InlineData("https://user:pw@hooks.example.com/a")]
    [InlineData("https://hooks.example.com:5001/a")]
    [InlineData("https://private.example.com/a")]
    [InlineData("https://rebound.example.com/a")]
    public async Task A_destination_that_is_not_allowed_is_not_saved(string url)
    {
        await using var hooks = await LabAsync();
        hooks.Resolver.Records["private.example.com"] = ["10.0.0.4"];

        var created = await hooks.Service.CreateAsync(hooks.Actor, new(url, null, false), Ct);

        Assert.Equal((WebhookOutcome.UrlNotAllowed, null), (created.Outcome, created.Secret));
        Assert.Empty(await hooks.Endpoints.ListAsync(hooks.Actor, Ct));
    }

    [Theory]
    [InlineData("https://hooks.default.svc/a")]
    [InlineData("https://hooks.default.svc.cluster.local/a")]
    [InlineData("https://printer.local/a")]
    [InlineData("https://hooks.corp.internal/a")]
    public async Task A_name_of_the_cluster_or_the_local_network_is_refused_without_asking_for_its_address(string url)
    {
        await using var hooks = await WebhookLab.CreateAsync(ScopedConnection, schema, lab: false);
        // An answer that would pass, were the name looked up.
        hooks.Resolver.Records[new Uri(url).Host] = ["93.184.215.14"];

        var created = await hooks.Service.CreateAsync(hooks.Actor, new(url, null, false), Ct);

        Assert.Equal(WebhookOutcome.UrlNotAllowed, created.Outcome);
        Assert.DoesNotContain(new Uri(url).Host, hooks.Resolver.Asked);
    }

    [Theory]
    [InlineData("portal.example.com")]
    [InlineData("alias.example.com")]
    [InlineData("direct.example.com")]
    public async Task A_destination_that_is_the_installation_itself_is_not_saved(string host)
    {
        await using var hooks = await LabAsync();
        hooks.Resolver.Records["portal.example.com"] = ["93.184.215.20"];
        hooks.Resolver.Records["alias.example.com"] = ["93.184.215.20"];
        hooks.Resolver.Records["direct.example.com"] = ["93.184.215.21"];
        var service = new WebhookEndpointService(hooks.Endpoints, hooks.Protector, hooks.Resolver,
            new WebhookRules(false, RefusedDestinations.Parse("portal.example.com,93.184.215.21", hooks.Resolver)));

        var created = await service.CreateAsync(hooks.Actor, new($"https://{host}/a", null, false), Ct);

        Assert.Equal(WebhookOutcome.UrlNotAllowed, created.Outcome);
    }

    [Fact]
    public async Task Only_types_of_the_catalog_can_be_asked_for_and_a_name_without_an_address_yet_is_saved()
    {
        await using var hooks = await LabAsync();
        foreach (var types in new IReadOnlyList<string>[] { [], ["email.opened"], ["webhook.test"],
            ["email.bounced", "email.bounced"] })
            Assert.Equal(WebhookOutcome.Invalid,
                (await hooks.Service.CreateAsync(hooks.Actor, new($"https://{WebhookLab.Public}/a", types, false), Ct)).Outcome);
        // Its record may not be published yet; the test delivery tells.
        Assert.Equal(WebhookOutcome.Done,
            (await hooks.Service.CreateAsync(hooks.Actor, new("https://later.example.com/a", null, false), Ct)).Outcome);
    }

    [Fact]
    public async Task No_runtime_role_reads_or_writes_the_tables()
    {
        await using var hooks = await LabAsync();
        await hooks.EndpointAsync();
        await using var dispatch = new NpgsqlConnection(hooks.DispatchConnection);
        await dispatch.OpenAsync(Ct);
        foreach (var sql in new[]
        {
            "SELECT count(*) FROM email_webhook_endpoints", "SELECT count(*) FROM email_webhook_deliveries",
            "SELECT count(*) FROM email_webhook_attempts", "SELECT count(*) FROM email_webhook_limits",
            "SELECT count(*) FROM email_events",
            $"SELECT * FROM rystem_webhook_list('{hooks.Lab.TenantId}','{hooks.Lab.AdminId}',0)",
            $"SELECT rystem_webhook_delete('{hooks.Lab.TenantId}','{hooks.Lab.AdminId}',0,'{Guid.NewGuid()}',1)"
        })
        {
            await using var command = new NpgsqlCommand(sql, dispatch);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }
        Assert.False(await hooks.Lab.ScalarAsync<bool>("SELECT bool_or(has_function_privilege('public',p.oid,'EXECUTE')) "
            + $"FROM pg_proc p WHERE p.pronamespace='{schema}'::regnamespace AND p.proname LIKE 'rystem_webhook%'"));
    }
}
