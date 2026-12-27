using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Services;

/// <summary>Services in the administration API (feature 014): managing them, and working inside one.</summary>
[Collection("DKIM signing")]
public sealed class ServiceHttpTests : TransportFixture
{
    private const string Services = "/api/admin/organizations/current/services";
    private const string Audit = "/api/admin/organizations/current/audit";
    private const string Domains = "/api/admin/email/domains";
    private const string Senders = "/api/admin/email/senders";
    private const string Groups = "/api/admin/email/sender-groups";
    private const string Keys = "/api/admin/email/api-keys";
    private const string Templates = "/api/admin/email/templates";
    private const string Messages = "/api/admin/email/messages";
    private const string Mailboxes = "/api/admin/mail/mailboxes";
    private const string Aliases = "/api/admin/mail/aliases";
    private const string MailUsers = "/api/admin/mail/users";
    private const string MailDomains = "/api/admin/mail/domains";

    private WebApplicationFactory<Program> host = null!;
    private TestBrowser platform = null!, admin = null!;
    private Guid tenant;

    private async Task<WebApplicationFactory<Program>> StartAsync()
    {
        host = Host(new()
        {
            ["EmailTemplates:Enabled"] = "true", ["EmailDns:RefreshEnabled"] = "false",
            ["Mail:Enabled"] = "true", ["MailPlatform:MxHostName"] = "mx.platform.test"
        });
        platform = await PlatformAsync(host);
        (tenant, admin) = await TenantAsync(host, platform, "Acme");
        return host;
    }

    private async Task StopAsync()
    {
        admin?.Dispose();
        platform?.Dispose();
        await host.DisposeAsync();
    }

    [Fact]
    public async Task An_administrator_adds_renames_archives_and_restores_services_and_nothing_is_deleted()
    {
        await StartAsync();
        var first = Assert.Single(await ServicesAsync());
        Assert.Equal(("Acme", true, false, 0L), (first.GetProperty("name").GetString(), first.GetProperty("isDefault").GetBoolean(),
            first.GetProperty("archived").GetBoolean(), first.GetProperty("version").GetInt64()));
        Assert.Equal((0, 0, 0, 0), Counts(first));

        var (status, app) = await SendAsync(admin, Services, new { name = "  Mobile App  " });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(("Mobile App", false, false), (app.GetProperty("name").GetString(), app.GetProperty("isDefault").GetBoolean(),
            app.GetProperty("archived").GetBoolean()));
        var id = app.GetProperty("id").GetGuid();
        Assert.Equal(["Acme", "Mobile App"], (await ServicesAsync()).Select(x => x.GetProperty("name").GetString()!));

        foreach (var name in new[] { "mobile APP", "ACME" })
            Assert.Equal("already_exists", await CodeAsync(admin, Services, new { name }, HttpStatusCode.Conflict));
        foreach (var name in new[] { null, "", "   ", "a\nb", new string('x', 81) })
            Assert.Equal("invalid_request", await CodeAsync(admin, Services, new { name }, HttpStatusCode.BadRequest));

        var renamed = await SendAsync(admin, $"{Services}/{first.GetProperty("id").GetGuid()}/rename", new { name = "Web shop", version = 0 });
        Assert.Equal((HttpStatusCode.OK, "Web shop", 1L), (renamed.Status, renamed.Body.GetProperty("name").GetString(),
            renamed.Body.GetProperty("version").GetInt64()));
        Assert.Equal("version_conflict", await CodeAsync(admin, $"{Services}/{id}/rename", new { name = "Other", version = 7 },
            HttpStatusCode.Conflict));
        Assert.Equal("already_exists", await CodeAsync(admin, $"{Services}/{id}/rename", new { name = "web shop", version = 0 },
            HttpStatusCode.Conflict));
        // The first service stays.
        Assert.Equal("conflict", await CodeAsync(admin, $"{Services}/{first.GetProperty("id").GetGuid()}/archive",
            new { version = 1 }, HttpStatusCode.Conflict));

        var archived = await SendAsync(admin, $"{Services}/{id}/archive", new { version = 0 });
        Assert.Equal((HttpStatusCode.OK, true, 1L), (archived.Status, archived.Body.GetProperty("archived").GetBoolean(),
            archived.Body.GetProperty("version").GetInt64()));
        // The name is free for another, and then the archived one cannot take it back as it is.
        var (again, other) = await SendAsync(admin, Services, new { name = "Mobile app" });
        Assert.Equal(HttpStatusCode.Created, again);
        Assert.Equal("already_exists", await CodeAsync(admin, $"{Services}/{id}/restore", new { version = 1 }, HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Services}/{other.GetProperty("id").GetGuid()}/rename",
            new { name = "Second", version = 0 })).Status);
        var restored = await SendAsync(admin, $"{Services}/{id}/restore", new { version = 1 });
        Assert.Equal((HttpStatusCode.OK, false, 2L), (restored.Status, restored.Body.GetProperty("archived").GetBoolean(),
            restored.Body.GetProperty("version").GetInt64()));
        Assert.Equal(["Web shop", "Mobile App", "Second"], (await ServicesAsync()).Select(x => x.GetProperty("name").GetString()!));

        var audit = (await ReadAsync(admin, Audit)).EnumerateArray().Select(x => x.GetProperty("action").GetString())
            .Where(x => x!.StartsWith("service.", StringComparison.Ordinal)).Reverse();
        Assert.Equal(["service.created", "service.renamed", "service.archived", "service.created", "service.renamed",
            "service.restored"], audit);
        using (var forged = await admin.SendAsync(HttpMethod.Post, Services, new { name = "Forged" }, forged: true))
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        await StopAsync();
    }

    [Fact]
    public async Task No_more_than_fifty_services()
    {
        await StartAsync();
        await ExecuteAsync($"""
            INSERT INTO organization_services(tenant_id,name) SELECT '{tenant}','s'||g FROM generate_series(1,48) g
            """);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(admin, Services, new { name = "Fiftieth" })).Status);
        Assert.Equal("limit_reached", await CodeAsync(admin, Services, new { name = "One more" }, HttpStatusCode.Conflict));
        await StopAsync();
    }

    [Fact]
    public async Task Every_item_belongs_to_one_service_and_nothing_crosses()
    {
        await StartAsync();
        var first = (await ServicesAsync())[0].GetProperty("id").GetGuid();
        var app = await CreateAsync(Services, new { name = "App" });
        var shop = await DomainAsync("shop.test", null);
        var mobile = await DomainAsync("app.test", app);
        var sender = await CreateAsync(Senders, new { domainId = shop, address = "s@shop.test" });
        var other = await CreateAsync(Senders, new { domainId = mobile, address = "s@app.test" });
        var group = await CreateAsync(Groups, new { name = "Operations" });
        var theirs = await CreateAsync(Groups, new { name = "Operations", serviceId = app });

        // Every item says its service, and each list shows one service when asked.
        foreach (var (path, ours, apps) in new[]
                 {
                     (Domains, shop, mobile), (Senders, sender, other), (Groups, group, theirs)
                 })
        {
            Assert.Equal(Pairs((ours, first), (apps, app)), Pairs(await ItemsAsync(path)));
            Assert.Equal(Pairs((apps, app)), Pairs(await ItemsAsync($"{path}?serviceId={app}")));
            Assert.Equal(Pairs((ours, first)), Pairs(await ItemsAsync($"{path}?serviceId={first}")));
            Assert.Empty(await ItemsAsync($"{path}?serviceId={Guid.NewGuid()}"));
        }

        await NotFoundAsync($"{Groups}/{group}/members/{other}", new { included = true, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Groups}/{theirs}/members/{other}",
            new { included = true, expectedVersion = 0 })).Status);

        // A key is of the service of what it is granted, and is never granted two.
        await NotFoundAsync(Keys, Key("mixed", ("sender", sender), ("sender", other)));
        await NotFoundAsync(Keys, Key("mixed", ("sender", sender), ("group", theirs)));
        var (issued, key) = await SendAsync(admin, Keys, Key("app", ("sender", other), ("group", theirs)));
        Assert.Equal(HttpStatusCode.Created, issued);
        var keyId = key.GetProperty("key").GetProperty("id").GetGuid();
        Assert.Equal(app, key.GetProperty("key").GetProperty("serviceId").GetGuid());
        var (rotated, next) = await SendAsync(admin, $"{Keys}/{keyId}/rotate", new { lifetimeDays = 5 });
        Assert.Equal(HttpStatusCode.Created, rotated);
        Assert.Equal(app, next.GetProperty("key").GetProperty("serviceId").GetGuid());
        var shopKey = (await SendAsync(admin, Keys, Key("shop", ("sender", sender)))).Body.GetProperty("key").GetProperty("id").GetGuid();
        Assert.Equal(Pairs((shopKey, first)), Pairs(await ItemsAsync($"{Keys}?serviceId={first}")));
        Assert.Equal(2, (await ItemsAsync($"{Keys}?serviceId={app}")).Count);

        // Templates: names are each service's own, and its senders and keys only.
        var welcome = await CreateAsync(Templates, new { name = "Welcome" });
        var mine = await CreateAsync(Templates, new { name = "Welcome", serviceId = app });
        Assert.Equal("already_exists", await CodeAsync(admin, Templates, new { name = "Welcome", serviceId = app },
            HttpStatusCode.Conflict));
        Assert.Equal(Pairs((mine, app)), Pairs(await ItemsAsync($"{Templates}?serviceId={app}")));
        Assert.Equal(Pairs((welcome, first), (mine, app)), Pairs(await ItemsAsync(Templates)));
        foreach (var usage in new[]
                 {
                     new { expectedRevision = 0, allSenders = false, senderIds = new[] { other }, allKeys = true, keyIds = Array.Empty<Guid>() },
                     new { expectedRevision = 0, allSenders = true, senderIds = Array.Empty<Guid>(), allKeys = false,
                         keyIds = new[] { next.GetProperty("key").GetProperty("id").GetGuid() } }
                 })
            await NotFoundAsync($"{Templates}/{welcome}/usage", usage);

        // What each service holds.
        var counted = await ServicesAsync();
        Assert.Equal([(1, 1, 1, 0), (1, 1, 1, 0)], counted.Select(Counts));
        await StopAsync();
    }

    [Fact]
    public async Task Mailboxes_and_aliases_take_the_service_of_their_domain_and_stay_in_it()
    {
        await StartAsync();
        var first = (await ServicesAsync())[0].GetProperty("id").GetGuid();
        var app = await CreateAsync(Services, new { name = "App" });
        var shop = await DomainAsync("shop.test", null);
        var mobile = await DomainAsync("app.test", app);
        var user = await CreateAsync(MailUsers, new { login = "anna", displayName = "Anna" });
        var box = await CreateAsync(Mailboxes, new { domainId = shop, localPart = "info", kind = "shared", displayName = "Info" });
        var theirs = await CreateAsync(Mailboxes, new { domainId = mobile, localPart = "info", kind = "shared", displayName = "Info" });
        // A mail user is a person of the organization and may be given mailboxes of several services (014-PD-02).
        foreach (var mailbox in new[] { box, theirs })
            using (var granted = await admin.SendAsync(HttpMethod.Post, $"{Mailboxes}/{mailbox}/access",
                       new { userId = user, read = true, write = false, sendAs = true }))
                Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);

        Assert.Equal(Pairs((box, first), (theirs, app)), Pairs(await ItemsAsync(Mailboxes, "mailboxes")));
        Assert.Equal(Pairs((theirs, app)), Pairs(await ItemsAsync($"{Mailboxes}?serviceId={app}", "mailboxes")));

        await NotFoundAsync(Aliases, new { domainId = shop, localPart = "team", mailboxIds = new[] { theirs } });
        var alias = await CreateAsync(Aliases, new { domainId = mobile, localPart = "team", mailboxIds = new[] { theirs } });
        await NotFoundAsync($"{Aliases}/{alias}", new { enabled = true, mailboxIds = new[] { theirs, box } });
        Assert.Equal(Pairs((alias, app)), Pairs(await ItemsAsync($"{Aliases}?serviceId={app}", "aliases")));
        Assert.Empty(await ItemsAsync($"{Aliases}?serviceId={first}", "aliases"));

        Assert.Equal([mobile], (await ItemsAsync($"{MailDomains}?serviceId={app}", "domains"))
            .Select(x => x.GetProperty("domainId").GetGuid()));
        await ExecuteAsync($"""
            INSERT INTO mail_inbound_domains(tenant_id,domain_id,name,state,postmaster_mailbox_id)
                VALUES ('{tenant}','{shop}','shop.test',2,'{box}')
            """);
        await NotFoundAsync($"{MailDomains}/{shop}/catch-all", new { mailboxId = theirs });
        Assert.Equal((0, 0, 0, 1), Counts((await ServicesAsync())[1]) with { Item1 = 0, Item2 = 0 });
        await StopAsync();
    }

    [Fact]
    public async Task An_archived_service_is_closed_to_new_things_and_keeps_what_it_has()
    {
        await StartAsync();
        var app = await CreateAsync(Services, new { name = "App" });
        var domain = await DomainAsync("app.test", app);
        var sender = await CreateAsync(Senders, new { domainId = domain, address = "s@app.test" });
        var (_, key) = await SendAsync(admin, Keys, Key("app", ("sender", sender)));
        var keyId = key.GetProperty("key").GetProperty("id").GetGuid();
        var box = await CreateAsync(Mailboxes, new { domainId = domain, localPart = "info", kind = "shared", displayName = "Info" });
        await ExecuteAsync($"INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1)");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Services}/{app}/archive", new { version = 0 })).Status);
        Assert.Equal((1, 1, 1, 1), Counts((await ServicesAsync())[1]));

        foreach (var (path, body) in new (string, object)[]
                 {
                     (Domains, new { name = "late.test", serviceId = app }),
                     (Senders, new { domainId = domain, address = "t@app.test" }),
                     (Groups, new { name = "Late", serviceId = app }),
                     (Keys, Key("late", ("sender", sender))),
                     ($"{Keys}/{keyId}/rotate", new { lifetimeDays = 5 }),
                     (Templates, new { name = "Late", serviceId = app }),
                     (Mailboxes, new { domainId = domain, localPart = "late", kind = "shared", displayName = "Late" }),
                     (Aliases, new { domainId = domain, localPart = "late", mailboxIds = new[] { box } }),
                     ($"{Messages}/test", new { senderId = sender, recipient = "a@example.org" })
                 })
        {
            var (status, result) = await SendAsync(admin, path, body);
            Assert.Equal((path, HttpStatusCode.Conflict, "service_archived"),
                (path, status, result.ValueKind == JsonValueKind.Object && result.TryGetProperty("code", out var code)
                    ? code.GetString() : null));
        }
        // What is there stays readable, and can still be switched off.
        Assert.Single(await ItemsAsync($"{Senders}?serviceId={app}"));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Senders}/{sender}/enabled", new { enabled = false })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Senders}/{sender}/enabled", new { enabled = true })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, $"{Keys}/{keyId}/revoke", new { })).Status);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Services}/{app}/restore", new { version = 1 })).Status);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(admin, Groups, new { name = "Late", serviceId = app })).Status);
        var test = await SendAsync(admin, $"{Messages}/test", new { senderId = sender, recipient = "a@example.org" });
        Assert.Equal(HttpStatusCode.Accepted, test.Status);
        var message = test.Body.GetProperty("id").GetGuid();
        Assert.Equal(Pairs((message, app)), Pairs(await ItemsAsync($"{Messages}?serviceId={app}", "items")));
        Assert.Empty(await ItemsAsync($"{Messages}?serviceId={(await ServicesAsync())[0].GetProperty("id").GetGuid()}", "items"));
        Assert.Equal(app, (await ReadAsync(admin, $"{Messages}/{message}")).GetProperty("serviceId").GetGuid());
        await StopAsync();
    }

    [Fact]
    public async Task A_template_is_tested_with_senders_of_its_service_only()
    {
        await StartAsync();
        var app = await CreateAsync(Services, new { name = "App" });
        var sender = await CreateAsync(Senders, new { domainId = await DomainAsync("shop.test", null), address = "s@shop.test" });
        await ExecuteAsync($"INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1)");
        var template = await CreateAsync(Templates, new { name = "Welcome", serviceId = app });
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(admin, $"{Templates}/{template}/draft", new { expectedRevision = 0 })).Status);
        var revision = (await ReadAsync(admin, $"{Templates}/{template}/versions/1")).GetProperty("revision").GetInt64();
        var (saved, _) = await SendAsync(admin, $"{Templates}/{template}/draft/save",
            new { expectedRevision = revision, subject = "Hi", textBody = "Hello" });
        Assert.Equal(HttpStatusCode.OK, saved);

        // Another service's sender is answered like one that does not exist.
        foreach (var other in new[] { sender, Guid.NewGuid() })
            Assert.Equal("sender_not_ready", await CodeAsync(admin, $"{Templates}/{template}/test-send",
                new { version = 1, senderId = other, recipient = "a@example.org", variables = new { },
                    requestId = Guid.NewGuid() },
                HttpStatusCode.Conflict));
        // Its own sender is taken, until the service is archived.
        var mine = await CreateAsync(Senders, new { domainId = await DomainAsync("app.test", app), address = "s@app.test" });
        object Test() => new { version = 1, senderId = mine, recipient = "a@example.org", variables = new { }, requestId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(admin, $"{Templates}/{template}/test-send", Test())).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, $"{Services}/{app}/archive", new { version = 0 })).Status);
        Assert.Equal("service_archived", await CodeAsync(admin, $"{Templates}/{template}/test-send", Test(), HttpStatusCode.Conflict));
        await StopAsync();
    }

    [Fact]
    public async Task Another_organizations_service_does_not_exist_here()
    {
        await StartAsync();
        var (_, other) = await TenantAsync(host, platform, "Other");
        using var __ = other;
        var (_, theirs) = await SendAsync(other, Services, new { name = "Theirs" });
        var id = theirs.GetProperty("id").GetGuid();

        Assert.Equal(["Acme"], (await ServicesAsync()).Select(x => x.GetProperty("name").GetString()!));
        await NotFoundAsync($"{Services}/{id}/rename", new { name = "Mine", version = 0 });
        await NotFoundAsync($"{Services}/{id}/archive", new { version = 0 });
        await NotFoundAsync($"{Services}/{id}/restore", new { version = 0 });
        foreach (var unknown in new[] { id, Guid.NewGuid() })
        {
            await NotFoundAsync(Domains, new { name = "late.test", serviceId = unknown });
            await NotFoundAsync(Groups, new { name = "Late", serviceId = unknown });
            await NotFoundAsync(Templates, new { name = "Late", serviceId = unknown });
            foreach (var path in new[] { Domains, Senders, Groups, Keys, Templates })
                Assert.Empty(await ItemsAsync($"{path}?serviceId={unknown}"));
        }
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM email_domains WHERE tenant_id='{tenant}'"));
        await StopAsync();
    }

    private async Task<List<JsonElement>> ServicesAsync() => [.. (await ReadAsync(admin, Services)).EnumerateArray()];

    private static (int, int, int, int) Counts(JsonElement service) => (service.GetProperty("domains").GetInt32(),
        service.GetProperty("senders").GetInt32(), service.GetProperty("apiKeys").GetInt32(),
        service.GetProperty("mailboxes").GetInt32());

    private async Task<Guid> CreateAsync(string path, object body)
    {
        var (status, result) = await SendAsync(admin, path, body);
        Assert.Equal((path, HttpStatusCode.Created), (path, status));
        return result.GetProperty("id").GetGuid();
    }

    private async Task<Guid> DomainAsync(string name, Guid? service)
    {
        var id = await CreateAsync(Domains, new { name, serviceId = service });
        await ExecuteAsync($"UPDATE email_domains SET claimed=true, verified_until=clock_timestamp()+interval '1 hour' WHERE id='{id}'");
        return id;
    }

    private async Task<List<JsonElement>> ItemsAsync(string path, string? property = null)
    {
        var body = await ReadAsync(admin, path);
        return [.. (property is null ? body : body.GetProperty(property)).EnumerateArray()];
    }

    private static string Pairs(params (Guid Id, Guid Service)[] items) =>
        string.Join(',', items.Select(x => $"{x.Id}:{x.Service}").Order());

    private static string Pairs(IEnumerable<JsonElement> items) => Pairs([.. items.Select(x =>
        (x.GetProperty("id").GetGuid(), x.GetProperty("serviceId").GetGuid()))]);

    private static object Key(string name, params (string Target, Guid Id)[] grants) => new
    {
        name, lifetimeDays = 5, grants = grants.Select(x => new { action = "email.send", target = x.Target, targetId = x.Id })
    };

    private async Task NotFoundAsync(string path, object body)
    {
        var (status, result) = await SendAsync(admin, path, body);
        Assert.Equal((path, HttpStatusCode.NotFound), (path, status));
        Assert.Equal("not_found", result.GetProperty("code").GetString());
    }
}
