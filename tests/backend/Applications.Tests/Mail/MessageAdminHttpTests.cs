using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The organization's message list, message detail and test send over HTTP (002-AC-26, 002-AC-27, 002-AC-28).</summary>
public sealed class MessageAdminHttpTests : TransportFixture
{
    private const string Messages = "/api/admin/email/messages";
    private const string Test = Messages + "/test";
    private const string Marker = "synthetic-body-marker";

    private sealed record Organization(Guid Id, TestBrowser Browser, Guid Domain, Guid Sender, Guid Other);

    private async Task<Organization> OrganizationAsync(WebApplicationFactory<Program> host, TestBrowser platform, string name,
        string domainName, bool transport = true)
    {
        var (id, browser) = await TenantAsync(host, platform, name);
        var (domain, sender, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync($"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{id}','{domain}','{domainName}',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address)
                VALUES ('{id}','{sender}','{domain}','sender@{domainName}'),('{id}','{other}','{domain}','other@{domainName}');
            """);
        if (transport) Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, Transport, Choice("platform_relay"))).Status);
        return new(id, browser, domain, sender, other);
    }

    /// <summary>A stored message with one relay unit; ages are minutes before now.</summary>
    private async Task<Guid> SeedAsync(Organization organization, int age, string state = "pending", Guid? sender = null,
        string subject = "Invoice", string[]? recipients = null, int? to = null, int? cc = null)
    {
        var id = Guid.NewGuid();
        var unit = Guid.NewGuid();
        var senderId = sender ?? organization.Sender;
        recipients ??= ["first@example.org"];
        var array = "ARRAY[" + string.Join(",", recipients.Select(x => $"'{x}'")) + "]::text[]";
        var done = state is "sent" or "failed" or "uncertain";
        var failure = state == "failed" ? "'permanent_failure'" : state == "uncertain" ? "'handoff_unknown'" : "NULL";
        var unitState = state switch { "sent" => "accepted", "handing_off" or "leased" => state, _ => state };
        var lease = state is "leased" or "handing_off" ? "gen_random_uuid(),clock_timestamp()+interval '1 minute'" : "NULL,NULL";
        await ExecuteAsync($"""
            INSERT INTO email_outbox(tenant_id,id,origin,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body,to_count,cc_count,
                fingerprint_version,created_at,state,failure_code,completed_at)
            SELECT '{organization.Id}','{id}','portal_test','{senderId}','{organization.Domain}',s.address,d.name,0,0,0,
                'seed-{id:N}',decode(repeat('00',32),'hex'),{array},'{subject}','{Marker}',{to?.ToString() ?? "NULL"},{cc?.ToString() ?? "NULL"},
                {(to is null ? 1 : 3)},clock_timestamp()-interval '{age} minutes','{state}',{failure},
                {(done ? "clock_timestamp()" : "NULL")}
            FROM email_senders s JOIN email_domains d ON d.id=s.domain_id WHERE s.id='{senderId}';
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,state,expires_at,lease_id,lease_until,completed_at)
                VALUES ('{organization.Id}','{id}','{unit}',1,'{unitState}',clock_timestamp()+interval '5 days',{lease},
                    {(done ? "clock_timestamp()" : "NULL")});
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                SELECT '{organization.Id}','{id}',g,'{unit}' FROM generate_series(1,{recipients.Length}) g;
            """);
        return id;
    }

    private static Guid[] Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToArray();

    private static string[] Texts(JsonElement items, string property) =>
        items.EnumerateArray().Select(x => x.GetProperty(property).ToString()).ToArray();

    [Fact]
    public async Task Only_an_administrator_reaches_messages_and_a_test_send_needs_a_csrf_token()
    {
        await using var host = Host();
        using var anonymous = new TestBrowser(host, "203.0.113.9");
        foreach (var path in new[] { Messages, $"{Messages}/{Guid.NewGuid()}" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.SendAsync(HttpMethod.Post, Test, new { senderId = Guid.NewGuid(), recipient = "a@example.org" })).StatusCode);

        using var platform = await PlatformAsync(host);
        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        using var response = await raw.PostAsync(Test, new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("csrf_invalid", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_list_is_newest_first_paged_and_filtered_by_state_sender_and_time_without_bodies()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var organization = await OrganizationAsync(host, platform, "Tenant one", "mail.test");
        using var _ = organization.Browser;
        var old = await SeedAsync(organization, 3000, "sent");
        var failed = await SeedAsync(organization, 20, "failed", organization.Other);
        var sending = await SeedAsync(organization, 10, "handing_off");
        var waiting = await SeedAsync(organization, 1);
        var browser = organization.Browser;

        var all = await ReadAsync(browser, Messages);
        Assert.Equal([waiting, sending, failed, old], Ids(all));
        Assert.Equal(["pending", "sending", "failed", "accepted_by_transport"], Texts(all.GetProperty("items"), "state"));
        Assert.Equal(JsonValueKind.Null, all.GetProperty("next").ValueKind);
        Assert.DoesNotContain(Marker, all.GetRawText(), StringComparison.Ordinal);

        var first = await ReadAsync(browser, Messages + "?limit=3");
        Assert.Equal([waiting, sending, failed], Ids(first));
        Assert.Equal(failed, first.GetProperty("next").GetGuid());
        var second = await ReadAsync(browser, $"{Messages}?limit=3&after={failed}");
        Assert.Equal([old], Ids(second));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next").ValueKind);

        Assert.Equal([failed], Ids(await ReadAsync(browser, Messages + "?state=failed")));
        Assert.Equal([sending], Ids(await ReadAsync(browser, Messages + "?state=sending")));
        Assert.Equal([old], Ids(await ReadAsync(browser, Messages + "?state=accepted_by_transport")));
        Assert.Equal([failed], Ids(await ReadAsync(browser, $"{Messages}?sender={organization.Other}")));
        static string At(int minutes) => DateTime.UtcNow.AddMinutes(-minutes).ToString("yyyy-MM-ddTHH:mm:ss'Z'");
        Assert.Equal([waiting, sending, failed], Ids(await ReadAsync(browser, $"{Messages}?from={At(60)}")));
        Assert.Equal([old], Ids(await ReadAsync(browser, $"{Messages}?to={At(60)}")));
        Assert.Equal([sending], Ids(await ReadAsync(browser, $"{Messages}?from={At(15)}&to={At(5)}")));

        foreach (var query in new[] { "limit=0", "limit=101", "state=delivered", "sender=none", "from=yesterday", "to=2026-12-24",
            "after=00000000-0000-0000-0000-000000000000" })
        {
            using var refused = await browser.SendAsync(HttpMethod.Get, $"{Messages}?{query}");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
    }

    [Fact]
    public async Task The_detail_shows_recipients_attempts_replies_and_transport_and_addresses_only_while_retained()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var organization = await OrganizationAsync(host, platform, "Tenant one", "mail.test");
        using var _ = organization.Browser;
        var message = await SeedAsync(organization, 5, recipients: ["to@example.org", "cc@example.org", "bcc@example.org"],
            to: 1, cc: 1);
        await ExecuteAsync($"""
            UPDATE email_outbox_recipients SET state='accepted', reply_code=250, enhanced_status='2.0.0' WHERE message_id='{message}' AND ordinal=1;
            UPDATE email_outbox_recipients SET state='rejected', reply_code=550, enhanced_status='5.1.1' WHERE message_id='{message}' AND ordinal=2;
            UPDATE email_outbox_recipients SET state='deferred', reply_code=451, enhanced_status='4.3.0' WHERE message_id='{message}' AND ordinal=3;
            UPDATE email_outbox_deliveries SET attempts=2, reason='relay_reply', reply_code=451, enhanced_status='4.3.0',
                next_attempt_at=clock_timestamp()+interval '5 minutes' WHERE message_id='{message}';
            INSERT INTO email_recipient_bounces(tenant_id,message_id,recipient_index,kind) VALUES ('{organization.Id}','{message}',1,2);
            """);

        var detail = await ReadAsync(organization.Browser, $"{Messages}/{message}");
        Assert.Equal(("portal_test", "pending", "sender@mail.test", "Invoice", true), (detail.GetProperty("origin").GetString(),
            detail.GetProperty("state").GetString(), detail.GetProperty("from").GetString(),
            detail.GetProperty("subject").GetString(), detail.GetProperty("retained").GetBoolean()));
        var recipients = detail.GetProperty("recipients");
        Assert.Equal(["to@example.org", "cc@example.org", "bcc@example.org"], Texts(recipients, "address"));
        Assert.Equal(["to", "cc", "bcc"], Texts(recipients, "kind"));
        Assert.Equal(["accepted", "rejected", "deferred"], Texts(recipients, "state"));
        Assert.Equal(["250", "550", "451"], Texts(recipients, "replyCode"));
        Assert.Equal(["2.0.0", "5.1.1", "4.3.0"], Texts(recipients, "enhancedStatus"));
        Assert.Equal(["bounced", "", ""], Texts(recipients, "bounce"));
        var unit = Assert.Single(detail.GetProperty("deliveries").EnumerateArray());
        Assert.Equal(("platform_relay", "pending", 2, "relay_reply", 451), (unit.GetProperty("transport").GetString(),
            unit.GetProperty("state").GetString(), unit.GetProperty("attempts").GetInt32(),
            unit.GetProperty("reason").GetString(), unit.GetProperty("replyCode").GetInt32()));
        Assert.True(unit.GetProperty("nextAttemptAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.DoesNotContain(Marker, detail.GetRawText(), StringComparison.Ordinal);
        Assert.Equal([message], Ids(await ReadAsync(organization.Browser, Messages)));

        await ExecuteAsync($"UPDATE email_outbox SET state='sent', completed_at=clock_timestamp(), recipients=NULL, subject=NULL, text_body=NULL, payload_purged_at=clock_timestamp() WHERE id='{message}'");
        detail = await ReadAsync(organization.Browser, $"{Messages}/{message}");
        Assert.False(detail.GetProperty("retained").GetBoolean());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("subject").ValueKind);
        Assert.Equal(["", "", ""], Texts(detail.GetProperty("recipients"), "address"));
        Assert.Equal(["accepted", "rejected", "deferred"], Texts(detail.GetProperty("recipients"), "state"));
        Assert.DoesNotContain("example.org", detail.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_detail_shows_the_events_in_order_and_the_list_none()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var organization = await OrganizationAsync(host, platform, "Tenant one", "mail.test");
        using var _ = organization.Browser;
        var message = await SeedAsync(organization, 5, recipients: ["to@example.org", "cc@example.org"], to: 1, cc: 1);
        await ExecuteAsync($"""
            UPDATE email_outbox_deliveries SET attempts=1 WHERE message_id='{message}';
            UPDATE email_outbox_recipients SET state='deferred', reply_code=451, enhanced_status='4.3.0' WHERE message_id='{message}' AND ordinal=1;
            UPDATE email_outbox_recipients SET state='rejected', reply_code=550, enhanced_status='5.1.1' WHERE message_id='{message}' AND ordinal=2;
            """);

        var detail = await ReadAsync(organization.Browser, $"{Messages}/{message}");

        var events = detail.GetProperty("events");
        Assert.Equal(["1", "2", "3"], Texts(events, "sequence"));
        Assert.Equal(["email.accepted", "email.deferred", "email.bounced"], Texts(events, "type"));
        Assert.Equal(["", "0", "1"], Texts(events, "recipientIndex"));
        Assert.Equal(["", "451", "550"], Texts(events, "smtpCode"));
        Assert.Equal(["", "temporary", "mailbox_unknown"], Texts(events, "reason"));
        Assert.Equal(["platform_relay", "platform_relay", "platform_relay"], Texts(events, "transport"));
        Assert.True(events[0].GetProperty("occurredAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.DoesNotContain("example.org", events.GetRawText(), StringComparison.Ordinal);
        Assert.False((await ReadAsync(organization.Browser, Messages)).GetProperty("items")[0].TryGetProperty("events", out var _));
    }

    [Fact]
    public async Task Another_organization_sees_and_sends_nothing_of_this_one()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var first = await OrganizationAsync(host, platform, "Tenant one", "one.test");
        var second = await OrganizationAsync(host, platform, "Tenant two", "two.test");
        using var _ = first.Browser;
        using var __ = second.Browser;
        var message = await SeedAsync(first, 1, "sent");

        Assert.Equal([message], Ids(await ReadAsync(first.Browser, Messages)));
        foreach (var stranger in new[] { second.Browser, platform })
        {
            Assert.Empty(Ids(await ReadAsync(stranger, Messages)));
            Assert.Empty(Ids(await ReadAsync(stranger, $"{Messages}?sender={first.Sender}")));
            Assert.Empty(Ids(await ReadAsync(stranger, $"{Messages}?after={message}")));
            using var hidden = await stranger.SendAsync(HttpMethod.Get, $"{Messages}/{message}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }
        Assert.Equal("sender_not_ready", await CodeAsync(second.Browser, Test,
            new { senderId = first.Sender, recipient = "owner@example.org" }, HttpStatusCode.Conflict));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task A_test_send_answers_with_the_message_and_a_stable_code_for_each_refusal()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var organization = await OrganizationAsync(host, platform, "Tenant one", "mail.test", transport: false);
        var browser = organization.Browser;
        using var _ = browser;
        object Request(Guid? sender = null, string recipient = "owner@example.org") =>
            new { senderId = sender ?? organization.Sender, recipient };

        Assert.Equal("transport_not_configured", await CodeAsync(browser, Test, Request(), HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, Transport, Choice("platform_relay"))).Status);
        Assert.Equal("recipient_invalid", await CodeAsync(browser, Test, Request(recipient: "nobody"), HttpStatusCode.BadRequest));
        Assert.Equal("sender_not_ready", await CodeAsync(browser, Test, Request(Guid.NewGuid()), HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(browser, Test,
            new { senderId = organization.Sender, recipient = "owner@example.org", text = "own content" })).Status);
        await ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) SELECT tenant_id,'blocked@example.org',id FROM administrators WHERE tenant_id='{organization.Id}'");
        Assert.Equal("recipient_suppressed", await CodeAsync(browser, Test, Request(recipient: "blocked@example.org"), HttpStatusCode.Conflict));

        var (status, sent) = await SendAsync(browser, Test, Request());
        Assert.Equal(HttpStatusCode.Accepted, status);
        var id = sent.GetProperty("id").GetGuid();
        var detail = await ReadAsync(browser, $"{Messages}/{id}");
        Assert.Equal(("portal_test", "pending", "sender@mail.test"), (detail.GetProperty("origin").GetString(),
            detail.GetProperty("state").GetString(), detail.GetProperty("from").GetString()));
        Assert.Equal(["owner@example.org"], Texts(detail.GetProperty("recipients"), "address"));
        Assert.Contains("Test message", detail.GetProperty("subject").GetString());

        for (var i = 1; i < 10; i++) Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(browser, Test, Request())).Status);
        using var limited = await browser.SendAsync(HttpMethod.Post, Test, Request());
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("test_limit_reached", (await limited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.InRange(limited.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
    }

    [Fact]
    public async Task A_test_send_over_the_allowance_or_of_a_paused_organization_has_its_own_code()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var organization = await OrganizationAsync(host, platform, "Tenant one", "mail.test", transport: true);
        var browser = organization.Browser;
        using var _ = browser;
        object Request() => new { senderId = organization.Sender, recipient = "owner@example.org" };
        await ExecuteAsync(
            $"UPDATE email_sending_controls SET per_hour=1, per_day=1 WHERE tenant_id='{organization.Id}'");
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(browser, Test, Request())).Status);

        using var limited = await browser.SendAsync(HttpMethod.Post, Test, Request());
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("sending_limit_reached", (await limited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.InRange(limited.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromHours(23), TimeSpan.FromHours(25));
        await ExecuteAsync($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{organization.Id}'
            """);
        Assert.Equal("sending_paused", await CodeAsync(browser, Test, Request(), HttpStatusCode.Conflict));
    }
}
