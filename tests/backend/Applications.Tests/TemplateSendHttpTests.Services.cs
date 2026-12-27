using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The public send request with a second service (014-AC-03, AC-04, AC-08, AC-10).</summary>
public sealed partial class TemplateSendHttpTests
{
    private const string Archived = """{"code":"service_archived"}""";

    private sealed record Application(Guid Service, Guid Sender, Guid Key, string Secret);

    /// <summary>A second service of the sending organization, with its own domain, sender and key.</summary>
    private async Task<Application> AppAsync()
    {
        var (service, domain) = (Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO organization_services(tenant_id,id,name) VALUES ('{actor.TenantId}','{service}','App');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until,service_id) VALUES
                ('{actor.TenantId}','{domain}','app.test',repeat('x',84),true,clock_timestamp()+interval '1 hour','{service}');
            """);
        var sender = (await new PostgresSenderStore(factory.Services.GetRequiredService<TenantDatabase>(),
            factory.Services.GetRequiredService<DomainAdmissionPolicy>()).CreateAsync(actor, domain, "news@app.test", Ct))
            .Sender!.Identity.Id;
        var issued = await keys.IssueAsync(actor, "app", 30, [new("email.send", GrantTarget.Sender, sender)], Ct);
        Assert.Equal(service, issued.Key!.ServiceId);
        return new(service, sender, issued.Key.Id, issued.Credential!.RevealOnce()!);
    }

    private static JsonObject From(Application app) => new()
    {
        ["senderId"] = app.Sender, ["from"] = "news@app.test", ["recipients"] = new JsonArray("ada@example.org"),
        ["subject"] = "Hello", ["textBody"] = "Hello"
    };

    private Task Archive(Application app, bool archived = true) => Execute(
        $"UPDATE organization_services SET archived_at={(archived ? "clock_timestamp()" : "NULL")} WHERE id='{app.Service}'");

    [Fact]
    public async Task An_archived_service_refuses_new_mail_of_its_keys_and_of_no_other()
    {
        var app = await AppAsync();
        var template = (await templates.CreateAsync(actor, "Order", Ct, app.Service)).Template!.Summary.Id;
        await PublishVersion(actor, template, "Hello {{name}}", null, "Hello {{name}}");
        var templated = From(app);
        templated.Remove("subject");
        templated.Remove("textBody");
        templated["templateId"] = template;
        templated["variables"] = new JsonObject { ["name"] = "Ada" };
        var first = await Send(From(app), "before", app.Secret);
        Assert.Equal(HttpStatusCode.Accepted, first.Status);

        await Archive(app);

        Assert.Equal((HttpStatusCode.Forbidden, Archived), await Send(From(app), "inline", app.Secret));
        Assert.Equal((HttpStatusCode.Forbidden, Archived), await Send(templated, "templated", app.Secret));
        // What was accepted stays accepted, and the other service is untouched.
        Assert.Equal(HttpStatusCode.Accepted, (await Send(From(app), "before", app.Secret)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "other", secretA)).Status);
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM email_outbox"));

        await Archive(app, false);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(From(app), "inline", app.Secret)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(templated, "templated", app.Secret)).Status);
    }

    [Fact]
    public async Task A_key_reaches_no_sender_and_no_template_of_another_service_and_usage_says_its_service()
    {
        var order = await Order();
        var app = await AppAsync();
        await Subscribe("active");
        var variables = new { name = "Ada", order = 1, link = "https://example.test", items = Array.Empty<string>() };

        // The other service's sender, and a template of the other service, are like ones that do not exist.
        var borrowed = Inline();
        Assert.NotEqual(HttpStatusCode.Accepted, (await Send(borrowed, "borrowed", app.Secret)).Status);
        Assert.NotEqual(HttpStatusCode.Accepted, (await Send(From(app), "stolen", secretA)).Status);
        var templated = Templated(order, variables);
        templated["senderId"] = app.Sender;
        templated["from"] = "news@app.test";
        Assert.Equal((HttpStatusCode.Forbidden, Unavailable), await Send(templated, "template", app.Secret));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));

        Assert.Equal(HttpStatusCode.Accepted, (await Send(From(app), "app", app.Secret)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Inline(), "first", secretA)).Status);
        Assert.Equal("App:1,Sending:1", await Scalar("""
            SELECT string_agg(s.name || ':' || u.quantity, ',' ORDER BY s.name) FROM marketplace_usage u
            JOIN organization_services s ON s.tenant_id = u.tenant_id AND s.id = u.service_id
            """));
    }
}
