using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Portal test messages are judged by the content filter as any other mail, and the operator sees how many
/// messages of each organization it refused (015-AC-22, AC-28).</summary>
public sealed partial class TemplateAdminHttpTests
{
    private const string TestSend = "/api/admin/email/messages/test", SendingPlatform = "/api/admin/platform/sending";

    [Fact]
    public async Task Portal_tests_are_judged_and_the_operator_counts_what_was_refused()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var host = Host().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["ContentFilter:Rspamd:Url"] = filter.Url })));
        using var platform = Client(host);
        using var tenant = Client(host);
        await ReadyTenant(platform, tenant, "Example organization");
        var id = (await Expect(await Send(tenant, Templates, new { name = "Order" }), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        var path = Templates + "/" + id;
        var draft = await Expect(await Send(tenant, path + "/draft", new { expectedRevision = 0 }), HttpStatusCode.Created);
        await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64(),
            subject = "Order", textBody = "{{note}}"
        }), HttpStatusCode.OK);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        var organization = (Guid)(await Scalar(db, "SELECT id FROM tenants WHERE name='Example organization'"))!;
        Guid domain = Guid.NewGuid(), sender = Guid.NewGuid();
        await Execute(db, $"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{organization}','{domain}','mail.acme-sender.com',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address)
                VALUES ('{organization}','{sender}','{domain}','news@mail.acme-sender.com');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{organization}',1);
            """);
        object Template(string note, Guid request) => new
        {
            version = 1, senderId = sender, recipient = "owner@example.org", variables = new { note }, requestId = request
        };
        var accepted = Guid.NewGuid();
        var first = await Expect(await Send(tenant, path + "/test-send", Template("Ready", accepted)), HttpStatusCode.Accepted);

        await Code(await Send(tenant, path + "/test-send", Template(FakeRspamd.Gtube, Guid.NewGuid())),
            HttpStatusCode.UnprocessableEntity, "content_rejected");
        filter.Answer = FakeRspamd.Behaviour.RejectAll;
        await Code(await Send(tenant, TestSend, new { senderId = sender, recipient = "owner@example.org" }),
            HttpStatusCode.UnprocessableEntity, "content_rejected");
        // A repeated request of an accepted test is answered as before, without being judged again.
        var checks = filter.Checks.Count;
        var again = await Expect(await Send(tenant, path + "/test-send", Template("Ready", accepted)), HttpStatusCode.Accepted);

        Assert.Equal(first.GetProperty("messageId").GetGuid(), again.GetProperty("messageId").GetGuid());
        Assert.Equal((3, 3), (checks, filter.Checks.Count));
        Assert.All(filter.Checks, x => Assert.Equal(organization.ToString("D"), x.Headers["User"]));
        Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM email_outbox"));
        Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM email_transport_audit WHERE action='message.test_sent'"));
        var overview = await Expect(await platform.GetAsync(SendingPlatform), HttpStatusCode.OK);
        var mine = overview.GetProperty("organizations").EnumerateArray()
            .Single(x => x.GetProperty("organizationId").GetGuid() == organization);
        Assert.Equal((2, 2), (mine.GetProperty("contentRefused").GetProperty("lastDay").GetInt32(),
            mine.GetProperty("contentRefused").GetProperty("lastMonth").GetInt32()));
        var other = overview.GetProperty("organizations").EnumerateArray()
            .First(x => x.GetProperty("organizationId").GetGuid() != organization);
        Assert.Equal(0, other.GetProperty("contentRefused").GetProperty("lastMonth").GetInt32());
        // It pauses nobody by itself.
        Assert.Equal(JsonValueKind.Null, mine.GetProperty("paused").ValueKind);
        // Older refusals leave the day, and then the month.
        await Execute(db, "UPDATE email_content_counts SET hour=hour-interval '2 days'");
        overview = await Expect(await platform.GetAsync(SendingPlatform), HttpStatusCode.OK);
        mine = overview.GetProperty("organizations").EnumerateArray()
            .Single(x => x.GetProperty("organizationId").GetGuid() == organization);
        Assert.Equal((0, 2), (mine.GetProperty("contentRefused").GetProperty("lastDay").GetInt32(),
            mine.GetProperty("contentRefused").GetProperty("lastMonth").GetInt32()));
    }

    /// <summary>A host with the filter, an organization with a ready sender and a published template.</summary>
    private sealed class Portal : IAsyncDisposable
    {
        public required WebApplicationFactory<Program> Host { get; init; }
        public required HttpClient Platform { get; init; }
        public required HttpClient Tenant { get; init; }
        public required NpgsqlConnection Db { get; init; }
        public Guid Organization { get; set; }
        public Guid Sender { get; } = Guid.NewGuid();
        public string Path { get; set; } = "";
        public object Test() => new { senderId = Sender, recipient = "owner@example.org" };
        public object Template(Guid? request = null) => new
        {
            version = 1, senderId = Sender, recipient = "owner@example.org", variables = new { note = "Ready" },
            requestId = request ?? Guid.NewGuid()
        };

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Platform.Dispose();
            Tenant.Dispose();
            await Host.DisposeAsync();
        }
    }

    private async Task<Portal> ReadyPortal(string filterUrl)
    {
        var host = Host().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["ContentFilter:Rspamd:Url"] = filterUrl })));
        var portal = new Portal
        {
            Host = host, Platform = Client(host), Tenant = Client(host), Db = new NpgsqlConnection(ScopedConnection)
        };
        await ReadyTenant(portal.Platform, portal.Tenant, "Example organization");
        var id = (await Expect(await Send(portal.Tenant, Templates, new { name = "Order" }), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        portal.Path = Templates + "/" + id;
        var draft = await Expect(await Send(portal.Tenant, portal.Path + "/draft", new { expectedRevision = 0 }),
            HttpStatusCode.Created);
        await Expect(await Send(portal.Tenant, portal.Path + "/draft/save", new
        {
            expectedRevision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64(),
            subject = "Order", textBody = "{{note}}"
        }), HttpStatusCode.OK);
        await portal.Db.OpenAsync();
        portal.Organization = (Guid)(await Scalar(portal.Db, "SELECT id FROM tenants WHERE name='Example organization'"))!;
        var domain = Guid.NewGuid();
        await Execute(portal.Db, $"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{portal.Organization}','{domain}','mail.acme-sender.com',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address)
                VALUES ('{portal.Organization}','{portal.Sender}','{domain}','news@mail.acme-sender.com');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{portal.Organization}',1);
            """);
        return portal;
    }

    private static Task Rename(Portal portal, string name) => Execute(portal.Db,
        $"UPDATE email_senders SET display_name='{name}', profile_version=profile_version+1 WHERE id='{portal.Sender}'");

    [Fact]
    public async Task The_name_of_the_sender_of_a_portal_test_is_judged()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var portal = await ReadyPortal(filter.Url);
        await Rename(portal, FakeRspamd.Gtube);

        await Code(await Send(portal.Tenant, TestSend, portal.Test()), HttpStatusCode.UnprocessableEntity, "content_rejected");
        await Code(await Send(portal.Tenant, portal.Path + "/test-send", portal.Template()),
            HttpStatusCode.UnprocessableEntity, "content_rejected");

        Assert.Equal(0L, await Scalar(portal.Db, "SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task A_portal_test_whose_sender_is_renamed_while_it_is_judged_is_not_queued()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var portal = await ReadyPortal(filter.Url);
        var request = portal.Template(Guid.NewGuid());
        // The two answer with the identifier of the message under different names.
        foreach (var (path, body, name, identifier) in new[]
        {
            (TestSend, portal.Test(), "First", "id"), (portal.Path + "/test-send", request, "Second", "messageId")
        })
        {
            filter.Meanwhile = _ => Rename(portal, name);
            await Code(await Send(portal.Tenant, path, body), HttpStatusCode.ServiceUnavailable, "content_check_unavailable");
            filter.Meanwhile = null;
            var accepted = await Expect(await Send(portal.Tenant, path, body), HttpStatusCode.Accepted);
            Assert.Equal(name, await Scalar(portal.Db,
                $"SELECT from_display_name FROM email_outbox WHERE id='{accepted.GetProperty(identifier).GetGuid()}'"));
        }
        Assert.Equal(2L, await Scalar(portal.Db, "SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task A_paused_organization_portal_tests_do_not_load_the_filter()
    {
        await using var filter = await FakeRspamd.StartAsync();
        await using var portal = await ReadyPortal(filter.Url);
        await Execute(portal.Db, $"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{portal.Organization}'
            """);

        await Code(await Send(portal.Tenant, TestSend, portal.Test()), HttpStatusCode.Conflict, "sending_paused");
        await Code(await Send(portal.Tenant, portal.Path + "/test-send", portal.Template()),
            HttpStatusCode.Conflict, "sending_paused");

        Assert.Empty(filter.Checks);
    }

    [Fact]
    public async Task A_portal_test_waits_for_a_filter_that_gives_no_verdict()
    {
        await using var filter = await FakeRspamd.StartAsync();
        filter.Answer = FakeRspamd.Behaviour.Fail;
        await using var portal = await ReadyPortal(filter.Url);

        await Code(await Send(portal.Tenant, TestSend, portal.Test()),
            HttpStatusCode.ServiceUnavailable, "content_check_unavailable");

        Assert.Equal(0L, await Scalar(portal.Db, "SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task The_operator_counts_what_was_accepted_unchecked()
    {
        var filter = await FakeRspamd.StartAsync();
        var url = filter.Url;
        await filter.DisposeAsync();
        await using var portal = await ReadyPortal(url);
        await Expect(await Send(portal.Tenant, TestSend, portal.Test()), HttpStatusCode.Accepted);
        var request = portal.Template(Guid.NewGuid());
        await Expect(await Send(portal.Tenant, portal.Path + "/test-send", request), HttpStatusCode.Accepted);
        // A repeated request stores nothing, and counts nothing.
        await Expect(await Send(portal.Tenant, portal.Path + "/test-send", request), HttpStatusCode.Accepted);

        async Task<(int, int)> Unchecked(bool own)
        {
            var overview = await Expect(await portal.Platform.GetAsync(SendingPlatform), HttpStatusCode.OK);
            var counted = overview.GetProperty("organizations").EnumerateArray()
                .First(x => x.GetProperty("organizationId").GetGuid() == portal.Organization == own)
                .GetProperty("contentUnchecked");
            return (counted.GetProperty("lastDay").GetInt32(), counted.GetProperty("lastMonth").GetInt32());
        }
        Assert.Equal((2, 2), await Unchecked(true));
        Assert.Equal((0, 0), await Unchecked(false));
        await Execute(portal.Db, "UPDATE email_content_counts SET hour=hour-interval '2 days'");
        Assert.Equal((0, 2), await Unchecked(true));
    }
}
