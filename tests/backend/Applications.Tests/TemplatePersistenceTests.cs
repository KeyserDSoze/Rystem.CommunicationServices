using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Templates with a tenant login holding exactly the grants of rystem_tenant.sql.</summary>
public sealed class TemplatePersistenceTests : DnsPersistenceFixture
{
    private const string Html = "<p>Hello {{name}}</p><a href=\"{{link}}\">Open</a>";
    private readonly Guid sender = Guid.NewGuid(), foreignSender = Guid.NewGuid(), key = Guid.NewGuid(), foreignKey = Guid.NewGuid();
    private PostgresTemplateStore store = null!;
    private TemplateService service = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await ExecuteAsync($"""
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES
                ('{tenant}','{sender}','{domain}','news@mail.example.test'),
                ('{foreignTenant}','{foreignSender}','{foreignDomain}','news@other.test');
            INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at) VALUES
                ('{tenant}','{key}','Billing',sha256('a'),clock_timestamp(),clock_timestamp()+interval '24 hours'),
                ('{foreignTenant}','{foreignKey}','Other',sha256('b'),clock_timestamp(),clock_timestamp()+interval '24 hours');
            """);
        store = new PostgresTemplateStore(database);
        service = new TemplateService(store, new TemplateCompiler(new MimeKitTemplateHtmlInspector()));
    }

    [Fact]
    public async Task A_name_is_validated_and_unique_until_the_template_is_archived()
    {
        Assert.Equal(DomainStatus.Invalid, (await service.CreateAsync(Actor, " invoice", Ct)).Status);
        Assert.Equal(DomainStatus.Invalid, (await service.CreateAsync(Actor, null, Ct)).Status);
        var created = await Created("Invoice");
        Assert.Equal((null, null, false, 0L), (created.Summary.CurrentVersion, created.Summary.DraftVersion,
            created.Summary.Archived, created.Summary.Revision));
        Assert.True(created.Usage.AllSenders && created.Usage.AllKeys);
        Assert.Empty(created.Versions);

        var again = await service.CreateAsync(Actor, "Invoice", Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.AlreadyExists), (again.Status, again.Reason));
        Assert.Equal(DomainStatus.Success, (await service.ArchiveAsync(Actor, created.Summary.Id, 0, Ct)).Status);
        var second = await Created("Invoice");
        var list = await service.ListAsync(Actor, null, 50, Ct);
        Assert.Equal(DomainStatus.Success, list.Status);
        Assert.Equal(new[] { created.Summary.Id, second.Summary.Id }.Order(), list.Templates!.Select(x => x.Id).Order());
        var page = (await service.ListAsync(Actor, null, 1, Ct)).Templates!;
        Assert.Single(page);
        Assert.Single((await service.ListAsync(Actor, page[0].Id, 50, Ct)).Templates!);
        Assert.Equal(DomainStatus.Invalid, (await service.ListAsync(Actor, null, 101, Ct)).Status);
    }

    [Fact]
    public async Task A_published_version_derives_its_text_becomes_current_and_never_changes()
    {
        var id = (await Created("Welcome")).Summary.Id;
        var draft = await service.CreateDraftAsync(Actor, id, 0, null, Ct);
        Assert.Equal(DomainStatus.Success, draft.Status);
        Assert.Equal(1, draft.Template!.Summary.DraftVersion);
        var empty = await service.PublishAsync(Actor, id, Revision(draft.Template, 1), Ct);
        Assert.Equal((DomainStatus.Invalid, "empty_part"), (empty.Status, empty.Error?.Reason));

        var saved = await Save(id, Revision(draft.Template, 1), new("Hi {{name}}", Html, null), "{\"name\":\"Ada\"}");
        Assert.Equal(DomainStatus.Success, saved.Status);
        Assert.Equal(["name", "link"], saved.Variables!);
        Assert.Null(saved.Version!.Content!.Text);
        var published = await service.PublishAsync(Actor, id, saved.Version.Version.Revision, Ct);
        Assert.Equal(DomainStatus.Success, published.Status);
        Assert.Contains("generated_text", published.Warnings!);
        Assert.Equal((1, null), (published.Template!.Summary.CurrentVersion, published.Template.Summary.DraftVersion));
        Assert.Equal(TemplateVersionState.Published, Assert.Single(published.Template.Versions).State);

        var version = await service.GetVersionAsync(Actor, id, 1, Ct);
        Assert.Equal(DomainStatus.Success, version.Status);
        Assert.True(version.Version!.Content!.TextGenerated);
        Assert.Contains("Open ({{link}})", version.Version.Content.Text);
        Assert.Equal("{\"name\":\"Ada\"}", version.Version.SampleVariables);
        Assert.NotNull(version.Version.Version.PublishedAt);

        Assert.Equal(DomainStatus.NotFound, (await Save(id, published.Template.Summary.Revision, new("x", null, "y"))).Status);
        foreach (var change in new[]
        {
            "UPDATE email_template_contents SET subject='changed'", "DELETE FROM email_template_contents",
            "UPDATE email_template_versions SET sample_variables='{}'", "UPDATE email_template_versions SET state='draft',published_at=NULL,published_by=NULL",
            "UPDATE email_template_versions SET revision=revision+1", "DELETE FROM email_template_versions"
        })
        {
            // Neither the tenant login nor the schema owner can rewrite history.
            var error = await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(tenant, change));
            Assert.True(error.SqlState is "23514" or "23503" or "42501", change + " " + error.SqlState);
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(change));
        }
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync($"""
            INSERT INTO email_template_contents(tenant_id,template_id,number,locale,subject,text_body)
                VALUES ('{tenant}','{id}',1,'it','Ciao','Ciao')
            """));
    }

    [Fact]
    public async Task Content_that_does_not_compile_is_refused_and_the_draft_is_unchanged()
    {
        var id = (await Created("Broken")).Summary.Id;
        var draft = (await service.CreateDraftAsync(Actor, id, 0, null, Ct)).Template!;
        var good = await Save(id, Revision(draft, 1), new("Subject", null, "Body {{name}}"));
        var bad = await Save(id, good.Version!.Version.Revision, new("Subject", "<p>ok</p>\n<a href={{link}}>x</a>", null));
        Assert.Equal(DomainStatus.Invalid, bad.Status);
        Assert.Equal(new TemplateCompileError("html", "placeholder_unquoted_value", 2, 9), bad.Error);
        Assert.Equal("subject", (await Save(id, good.Version.Version.Revision, new("{{#if a}}", null, "x"))).Error?.Part);
        Assert.Equal(DomainStatus.Invalid, (await Save(id, good.Version.Version.Revision, new("s", null, "x"),
            "{\"a\":\"" + new string('x', 17000) + "\"}")).Status);
        var stored = await service.GetVersionAsync(Actor, id, 1, Ct);
        Assert.Equal(("Body {{name}}", good.Version.Version.Revision),
            (stored.Version!.Content!.Text, stored.Version.Version.Revision));
    }

    [Fact]
    public async Task Stale_revisions_conflict_and_nothing_is_overwritten()
    {
        var id = (await Created("Concurrent")).Summary.Id;
        var draft = (await service.CreateDraftAsync(Actor, id, 0, null, Ct)).Template!;
        var again = await service.CreateDraftAsync(Actor, id, draft.Summary.Revision, null, Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.AlreadyExists), (again.Status, again.Reason));
        var stale = await service.CreateDraftAsync(Actor, id, 0, null, Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.VersionConflict), (stale.Status, stale.Reason));

        var first = await Save(id, Revision(draft, 1), new("First", null, "one"));
        var second = await Save(id, Revision(draft, 1), new("Second", null, "two"));
        Assert.Equal((DomainStatus.Conflict, DomainReason.VersionConflict), (second.Status, second.Reason));
        var publish = await service.PublishAsync(Actor, id, Revision(draft, 1), Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.VersionConflict), (publish.Status, publish.Reason));
        Assert.Equal("First", (await service.GetVersionAsync(Actor, id, 1, Ct)).Version!.Content!.Subject);

        // A revision never comes back, even for a draft that replaces a discarded one.
        var removed = await service.DeleteDraftAsync(Actor, id, first.Version!.Version.Revision, Ct);
        Assert.Equal(DomainStatus.Success, removed.Status);
        Assert.Null(removed.Template!.Summary.DraftVersion);
        var replaced = (await service.CreateDraftAsync(Actor, id, removed.Template.Summary.Revision, null, Ct)).Template!;
        Assert.Equal(1, replaced.Summary.DraftVersion);
        Assert.True(Revision(replaced, 1) > first.Version.Version.Revision);
    }

    [Fact]
    public async Task Versions_are_activated_retired_and_copied_into_new_drafts()
    {
        var id = (await Created("Versions")).Summary.Id;
        var one = await Publish(id, new("One", "<p>one</p>", null));
        var two = await Publish(id, new("Two", null, "two"));
        Assert.Equal(2, two.Summary.CurrentVersion);

        var currentRetire = await service.RetireAsync(Actor, id, two.Summary.Revision, 2, Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.None), (currentRetire.Status, currentRetire.Reason));
        Assert.Equal(DomainStatus.NotFound, (await service.ActivateAsync(Actor, id, two.Summary.Revision, 3, Ct)).Status);
        var stale = await service.ActivateAsync(Actor, id, one.Summary.Revision, 1, Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.VersionConflict), (stale.Status, stale.Reason));
        var activated = (await service.ActivateAsync(Actor, id, two.Summary.Revision, 1, Ct)).Template!;
        Assert.Equal(1, activated.Summary.CurrentVersion);
        var retired = (await service.RetireAsync(Actor, id, activated.Summary.Revision, 2, Ct)).Template!;
        Assert.Equal(TemplateVersionState.Retired, retired.Versions.Single(x => x.Number == 2).State);
        Assert.Equal(DomainStatus.Conflict, (await service.ActivateAsync(Actor, id, retired.Summary.Revision, 2, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.RetireAsync(Actor, id, retired.Summary.Revision, 2, Ct)).Status);

        Assert.Equal(DomainStatus.NotFound,
            (await service.CreateDraftAsync(Actor, id, retired.Summary.Revision, 9, Ct)).Status);
        var draft = (await service.CreateDraftAsync(Actor, id, retired.Summary.Revision, 1, Ct)).Template!;
        Assert.Equal(3, draft.Summary.DraftVersion);
        var copy = (await service.GetVersionAsync(Actor, id, 3, Ct)).Version!;
        // A generated text is derived again from the edited HTML, not carried over.
        Assert.Equal(("One", "<p>one</p>", null, false),
            (copy.Content!.Subject, copy.Content.Html, copy.Content.Text, copy.Content.TextGenerated));
        Assert.Equal(DomainStatus.Conflict, (await service.ActivateAsync(Actor, id, draft.Summary.Revision, 3, Ct)).Status);
    }

    [Fact]
    public async Task Usage_is_limited_to_existing_senders_and_keys_of_the_organization()
    {
        var created = await Created("Restricted");
        var id = created.Summary.Id;
        foreach (var unknown in new[]
        {
            new TemplateUsage(false, [foreignSender], true, []), new TemplateUsage(false, [Guid.NewGuid()], true, []),
            new TemplateUsage(true, [], false, [foreignKey]), new TemplateUsage(true, [], false, [Guid.NewGuid()])
        })
            Assert.Equal(DomainStatus.NotFound, (await service.SetUsageAsync(Actor, id, 0, unknown, Ct)).Status);
        foreach (var invalid in new[]
        {
            new TemplateUsage(true, [sender], true, []), new TemplateUsage(true, [], true, [key]),
            new TemplateUsage(false, Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray(), true, []),
            new TemplateUsage(true, [], false, Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray())
        })
            Assert.Equal(DomainStatus.Invalid, (await service.SetUsageAsync(Actor, id, 0, invalid, Ct)).Status);

        var set = await service.SetUsageAsync(Actor, id, 0, new(false, [sender, sender], false, [key]), Ct);
        Assert.Equal(DomainStatus.Success, set.Status);
        var usage = (await service.GetAsync(Actor, id, Ct)).Template!.Usage;
        Assert.Equal((false, false), (usage.AllSenders, usage.AllKeys));
        Assert.Equal([sender], usage.SenderIds);
        Assert.Equal([key], usage.KeyIds);
        // Selected with an empty list means nobody.
        var none = (await service.SetUsageAsync(Actor, id, set.Template!.Summary.Revision, new(false, [], true, []), Ct)).Template!;
        Assert.Empty(none.Usage.SenderIds);
        Assert.Empty(none.Usage.KeyIds);
        Assert.True(none.Usage.AllKeys);
    }

    [Fact]
    public async Task Template_and_version_counts_are_bounded()
    {
        await ExecuteAsync($"""
            INSERT INTO email_templates(tenant_id,id,name) SELECT '{tenant}',gen_random_uuid(),'T'||n FROM generate_series(1,100) n
            """);
        var full = await service.CreateAsync(Actor, "One more", Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.LimitReached), (full.Status, full.Reason));
        await ExecuteAsync("UPDATE email_templates SET archived=true WHERE name='T1'");
        var id = (await Created("One more")).Summary.Id;
        await ExecuteAsync($"""
            INSERT INTO email_templates(tenant_id,id,name,archived)
                SELECT '{tenant}',gen_random_uuid(),'A'||n,true FROM generate_series(1,899) n;
            UPDATE email_templates SET archived=true WHERE name='T2';
            INSERT INTO email_template_versions(tenant_id,template_id,number,state,published_at,published_by)
                SELECT '{tenant}','{id}',n,'published',clock_timestamp(),'{admin}' FROM generate_series(1,100) n
            """);
        var total = await service.CreateAsync(Actor, "Past the total", Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.LimitReached), (total.Status, total.Reason));
        var versions = await service.CreateDraftAsync(Actor, id, 0, null, Ct);
        Assert.Equal((DomainStatus.Conflict, DomainReason.LimitReached), (versions.Status, versions.Reason));
    }

    [Fact]
    public async Task An_archived_template_refuses_every_change()
    {
        var id = (await Created("Old")).Summary.Id;
        var published = await Publish(id, new("Old", null, "old"));
        var draft = (await service.CreateDraftAsync(Actor, id, published.Summary.Revision, 1, Ct)).Template!;
        var archived = (await service.ArchiveAsync(Actor, id, draft.Summary.Revision, Ct)).Template!;
        Assert.True(archived.Summary.Archived);
        var revision = archived.Summary.Revision;
        Assert.Equal(DomainStatus.Conflict, (await Save(id, Revision(archived, 2), new("x", null, "y"))).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.PublishAsync(Actor, id, Revision(archived, 2), Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.DeleteDraftAsync(Actor, id, Revision(archived, 2), Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.ActivateAsync(Actor, id, revision, 1, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.RetireAsync(Actor, id, revision, 1, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.ArchiveAsync(Actor, id, revision, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.CreateDraftAsync(Actor, id, revision, null, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await service.SetUsageAsync(Actor, id, revision, new(true, [], true, []), Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await service.GetVersionAsync(Actor, id, 1, Ct)).Status);
    }

    [Fact]
    public async Task Another_organization_reads_and_changes_nothing()
    {
        var id = (await Created("Private")).Summary.Id;
        var published = await Publish(id, new("Private", null, "secret wording"));
        Assert.Empty((await service.ListAsync(Foreign, null, 50, Ct)).Templates!);
        Assert.Equal(DomainStatus.NotFound, (await service.GetAsync(Foreign, id, Ct)).Status);
        Assert.Equal(DomainStatus.NotFound, (await service.GetVersionAsync(Foreign, id, 1, Ct)).Status);
        var revision = published.Summary.Revision;
        Assert.Equal(DomainStatus.NotFound, (await service.CreateDraftAsync(Foreign, id, revision, 1, Ct)).Status);
        Assert.Equal(DomainStatus.NotFound, (await service.ActivateAsync(Foreign, id, revision, 1, Ct)).Status);
        Assert.Equal(DomainStatus.NotFound, (await service.ArchiveAsync(Foreign, id, revision, Ct)).Status);
        Assert.Equal(DomainStatus.NotFound, (await service.SetUsageAsync(Foreign, id, revision, new(true, [], true, []), Ct)).Status);
        foreach (var table in new[] { "email_templates", "email_template_versions", "email_template_contents", "email_template_audit" })
        {
            Assert.Equal(0L, await AsTenantAsync(foreignTenant, $"SELECT count(*) FROM {table}"));
            Assert.Equal(0L, await AsTenantAsync(null, $"SELECT count(*) FROM {table}"));
            Assert.NotEqual(0L, await AsTenantAsync(tenant, $"SELECT count(*) FROM {table}"));
        }
        await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(foreignTenant,
            $"INSERT INTO email_templates(tenant_id,id,name) VALUES ('{tenant}',gen_random_uuid(),'Planted')"));
        // A disabled or stale administrator changes nothing.
        Assert.Equal(DomainStatus.Forbidden, (await service.CreateAsync(Actor with { Version = 9 }, "Stale", Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden, (await service.ListAsync(Actor with { TenantId = foreignTenant }, null, 50, Ct)).Status);
    }

    [Fact]
    public async Task Every_change_is_audited_without_content()
    {
        var id = (await Created("Audited")).Summary.Id;
        var one = await Publish(id, new("Secret subject", null, "secret wording"));
        var two = await Publish(id, new("Secret subject", null, "secret wording two"));
        var activated = (await service.ActivateAsync(Actor, id, two.Summary.Revision, 1, Ct)).Template!;
        var retired = (await service.RetireAsync(Actor, id, activated.Summary.Revision, 2, Ct)).Template!;
        var usage = (await service.SetUsageAsync(Actor, id, retired.Summary.Revision, new(true, [], true, []), Ct)).Template!;
        var draft = (await service.CreateDraftAsync(Actor, id, usage.Summary.Revision, null, Ct)).Template!;
        var deleted = (await service.DeleteDraftAsync(Actor, id, Revision(draft, 3), Ct)).Template!;
        Assert.Equal(DomainStatus.Success, (await service.ArchiveAsync(Actor, id, deleted.Summary.Revision, Ct)).Status);
        Assert.Equal("template.activated:1,template.archived:,template.created:,template.draft_created:1," +
            "template.draft_created:2,template.draft_created:3,template.draft_deleted:3,template.draft_saved:1," +
            "template.draft_saved:2,template.published:1,template.published:2,template.retired:2,template.usage_changed:",
            await ScalarAsync("SELECT string_agg(action||':'||coalesce(version_number::text,''),',' ORDER BY action,version_number) FROM email_template_audit"));
        Assert.DoesNotContain("secret", (string)(await ScalarAsync("SELECT string_agg(a::text,' ') FROM email_template_audit a"))!,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(one);
    }

    [Fact]
    public async Task The_grants_are_exact_and_checked_at_startup()
    {
        await store.ValidateAsync(Ct);
        var login = (string)(await AsTenantAsync(tenant, "SELECT current_user::text"))!;
        foreach (var excess in new[]
        {
            "DELETE ON email_templates", "UPDATE(name) ON email_templates", "UPDATE ON email_template_audit",
            "DELETE ON email_template_audit", "TRUNCATE ON email_template_contents", "UPDATE(number) ON email_template_versions",
            "UPDATE(sender_id) ON email_template_senders", "UPDATE(key_id) ON email_template_keys"
        })
        {
            await ExecuteAsync($"GRANT {excess} TO {login}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => database.ValidateAsync(Ct));
            await ExecuteAsync($"REVOKE {excess} FROM {login}");
            await database.ValidateAsync(Ct);
        }
        await ExecuteAsync($"REVOKE INSERT ON email_template_contents FROM {login}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ValidateAsync(Ct));
    }

    private async Task<StoredTemplate> Created(string name)
    {
        var result = await service.CreateAsync(Actor, name, Ct);
        Assert.Equal(DomainStatus.Success, result.Status);
        return result.Template!;
    }

    private static long Revision(StoredTemplate template, int number) => template.Versions.Single(x => x.Number == number).Revision;

    private Task<TemplateVersionView> Save(Guid id, long revision, TemplateSource source, string? sample = null) =>
        service.SaveDraftAsync(Actor, id, revision, source, sample, Ct);

    private async Task<StoredTemplate> Publish(Guid id, TemplateSource source)
    {
        var current = (await service.GetAsync(Actor, id, Ct)).Template!;
        var draft = (await service.CreateDraftAsync(Actor, id, current.Summary.Revision, null, Ct)).Template!;
        var saved = await Save(id, Revision(draft, draft.Summary.DraftVersion!.Value), source);
        Assert.Equal(DomainStatus.Success, saved.Status);
        var published = await service.PublishAsync(Actor, id, saved.Version!.Version.Revision, Ct);
        Assert.Equal(DomainStatus.Success, published.Status);
        return published.Template!;
    }
}
