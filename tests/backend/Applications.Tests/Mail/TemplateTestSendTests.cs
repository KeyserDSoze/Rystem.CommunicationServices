using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Templates;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A template test from the portal: the administrator chooses a sender, no API key is involved and the message
/// takes the same path as any other (011-AC-18, 011-AC-19).</summary>
[Collection("DKIM signing")]
public sealed class TemplateTestSendTests : PostgresHostFixture
{
    private const string Recipient = "owner@example.org";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync() => DeliveryLab.CreateAsync(ScopedConnection, schema);

    private static TemplateService Templates(TenantDatabase database) =>
        new(new PostgresTemplateStore(database), new TemplateCompiler(new MimeKitTemplateHtmlInspector()));

    private static TemplateTestSendService Service(TenantDatabase database) =>
        new(Templates(database), new PostgresMessageQueryStore(database), new PostgresTemplateTestSendStore(database),
            new DomainAdmissionPolicy(allowTestDomains: true));

    private static TemplateVariables Named(string name) =>
        TemplateVariables.TryCreate(TemplateValue.Object([new("name", TemplateValue.String(name))]))!;

    /// <summary>A template with one draft that shows the variable "name".</summary>
    private static async Task<Guid> TemplateAsync(DeliveryLab lab, string name = "Welcome",
        string html = "<p>Hello {{name}}</p>")
    {
        var templates = Templates(lab.Database);
        var id = (await templates.CreateAsync(lab.Actor, name, Ct)).Template!.Summary.Id;
        var draft = (await templates.CreateDraftAsync(lab.Actor, id, 0, null, Ct)).Template!;
        Assert.Equal(DomainStatus.Success, (await templates.SaveDraftAsync(lab.Actor, id, draft.Versions[0].Revision,
            new("Welcome {{name}}", html, null), null, Ct)).Status);
        return id;
    }

    private static Task<TemplateTestResult> SendAsync(DeliveryLab lab, Guid template, Guid? request = null,
        int version = 1, Guid? sender = null, string recipient = Recipient, TemplateVariables? variables = null,
        MembershipActor? actor = null) =>
        Service(lab.Database).SendAsync(actor ?? lab.Actor, template, version, sender ?? lab.SenderId, recipient,
            variables ?? Named("Ada & Co"), request ?? Guid.NewGuid(), Ct);

    private static Task<long> CountAsync(DeliveryLab lab) => lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox");

    [Fact]
    public async Task A_draft_test_is_rendered_signed_delivered_marked_and_audited()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        var sent = await SendAsync(lab, template);
        Assert.Equal(TemplateTestStatus.Enqueued, sent.Status);
        var message = sent.MessageId!.Value;
        Assert.Equal($"portal_test:true:{template}:1::32:2", await lab.ScalarAsync<string>($"""
            SELECT concat_ws(':',origin,(key_id IS NULL)::text,template_id,template_version,template_locale,
                octet_length(request_fingerprint),fingerprint_version) FROM email_outbox WHERE id='{message}'
            """));
        var audit = await lab.ScalarAsync<string>(
            "SELECT string_agg(a::text,'|') FROM email_transport_audit a WHERE action='message.test_sent'");
        Assert.Contains(message.ToString(), audit);
        Assert.Contains(lab.AdminId.ToString(), audit);
        Assert.DoesNotContain("example.org", audit);
        Assert.DoesNotContain("Ada", audit);

        await using var peer = new FakeSmtpPeer();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        Assert.Equal(("sent", (string?)null, 1), await lab.MessageAsync(message));
        using var delivered = MimeKit.MimeMessage.Load(new MemoryStream(Assert.Single(peer.Messages)));
        Assert.Equal("Welcome Ada & Co", delivered.Subject);
        Assert.Contains("<p>Hello Ada &amp; Co</p>", delivered.HtmlBody);
        Assert.Contains("Hello Ada & Co", delivered.TextBody);
        Assert.Equal(Recipient, Assert.Single(delivered.To.Mailboxes).Address);
        Assert.Contains("d=mail.test", delivered.Headers["DKIM-Signature"]);
    }

    [Fact]
    public async Task Preview_and_test_send_show_an_inert_unsubscribe_link_and_send_no_header()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab, html: "<p>Hello {{name}} <a href=\"{{@unsubscribeUrl}}\">Leave</a></p>");
        const string inert = "href=\"https://unsubscribe.invalid/preview\"";

        var preview = await Templates(lab.Database).PreviewAsync(lab.Actor, template, 1, Named("Ada"), Ct);
        Assert.Contains(inert, preview.Rendering?.Html);
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync(lab, template)).Status);

        await using var peer = new FakeSmtpPeer();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        using var delivered = MimeKit.MimeMessage.Load(new MemoryStream(Assert.Single(peer.Messages)));
        Assert.Contains(inert, delivered.HtmlBody);
        Assert.DoesNotContain(delivered.Headers, x => x.Field.StartsWith("List-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_unsubscribe_tokens"));
    }

    [Fact]
    public async Task A_direct_test_waits_for_the_records_of_the_sender_domain()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        await lab.ExecuteAsync($"""
            UPDATE email_direct_settings SET enabled=true;
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                VALUES ('{lab.TenantId}',true,true,true,1)
            """);
        await lab.SelectAsync(TransportKind.Direct);

        Assert.Equal(TemplateTestStatus.SenderDomainNotReady, (await SendAsync(lab, template)).Status);
        Assert.Equal(0L, await CountAsync(lab));
    }

    [Fact]
    public async Task One_request_identifier_stores_one_message()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        var request = Guid.NewGuid();
        var first = await SendAsync(lab, template, request);
        Assert.Equal(TemplateTestStatus.Enqueued, first.Status);
        var again = await SendAsync(lab, template, request);
        Assert.Equal((TemplateTestStatus.Enqueued, first.MessageId), (again.Status, again.MessageId));
        Assert.Equal(TemplateTestStatus.RequestReused,
            (await SendAsync(lab, template, request, variables: Named("Bob"))).Status);
        Assert.Equal(TemplateTestStatus.RequestReused,
            (await SendAsync(lab, template, request, recipient: "other@example.org")).Status);
        Assert.Equal(1, await CountAsync(lab));

        // A retry after the draft changed still answers with the message that exists.
        var templates = Templates(lab.Database);
        var revision = (await templates.GetAsync(lab.Actor, template, Ct)).Template!.Versions[0].Revision;
        Assert.Equal(DomainStatus.Success, (await templates.SaveDraftAsync(lab.Actor, template, revision,
            new("Changed {{name}}", null, "Changed"), null, Ct)).Status);
        Assert.Equal(first.MessageId, (await SendAsync(lab, template, request)).MessageId);

        var shared = Guid.NewGuid();
        var both = await Task.WhenAll(SendAsync(lab, template, shared), SendAsync(lab, template, shared));
        Assert.All(both, x => Assert.Equal(TemplateTestStatus.Enqueued, x.Status));
        Assert.Equal(both[0].MessageId, both[1].MessageId);
        Assert.Equal(2, await CountAsync(lab));
    }

    [Fact]
    public async Task Only_the_sender_restriction_applies_and_an_unusable_version_is_refused()
    {
        await using var lab = await LabAsync();
        var templates = Templates(lab.Database);
        var template = await TemplateAsync(lab);
        async Task<long> RevisionAsync() => (await templates.GetAsync(lab.Actor, template, Ct)).Template!.Summary.Revision;
        async Task Usage(TemplateUsage usage) => Assert.Equal(DomainStatus.Success,
            (await templates.SetUsageAsync(lab.Actor, template, await RevisionAsync(), usage, Ct)).Status);

        await Usage(new(true, [], false, []));
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync(lab, template)).Status);
        await Usage(new(false, [], true, []));
        Assert.Equal(TemplateTestStatus.SenderNotAllowed, (await SendAsync(lab, template)).Status);
        await Usage(new(false, [lab.SenderId], true, []));
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync(lab, template)).Status);

        var draft = (await templates.GetVersionAsync(lab.Actor, template, 1, Ct)).Version!.Version.Revision;
        Assert.Equal(DomainStatus.Success, (await templates.PublishAsync(lab.Actor, template, draft, Ct)).Status);
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync(lab, template)).Status);
        await lab.ExecuteAsync($"UPDATE email_template_versions SET state='retired' WHERE template_id='{template}'");
        Assert.Equal(TemplateTestStatus.TemplateUnavailable, (await SendAsync(lab, template)).Status);
        var archived = await TemplateAsync(lab, "Archived");
        Assert.Equal(DomainStatus.Success, (await templates.ArchiveAsync(lab.Actor, archived,
            (await templates.GetAsync(lab.Actor, archived, Ct)).Template!.Summary.Revision, Ct)).Status);
        Assert.Equal(TemplateTestStatus.TemplateUnavailable, (await SendAsync(lab, archived)).Status);
        Assert.Equal(3, await CountAsync(lab));
    }

    [Fact]
    public async Task A_refused_test_stores_nothing_and_says_why()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        async Task<TemplateTestStatus> Try(Guid? id = null, int version = 1, Guid? sender = null,
            string recipient = Recipient, TemplateVariables? variables = null, MembershipActor? actor = null) =>
            (await SendAsync(lab, id ?? template, null, version, sender, recipient, variables, actor)).Status;

        foreach (var invalid in new[] { "", "nobody", "a@example.org, b@example.org", "a@example.org\r\nBcc: x@example.org" })
            Assert.Equal(TemplateTestStatus.RecipientInvalid, await Try(recipient: invalid));
        Assert.Equal(TemplateTestStatus.NotFound, await Try(Guid.NewGuid()));
        Assert.Equal(TemplateTestStatus.NotFound, await Try(version: 2));
        Assert.Equal(TemplateTestStatus.Forbidden, await Try(actor: lab.Actor with { Version = 1 }));
        Assert.Equal(TemplateTestStatus.NotFound, await Try(actor: lab.Actor with { TenantId = Guid.NewGuid() }) switch
        {
            TemplateTestStatus.Forbidden => TemplateTestStatus.NotFound,
            var other => other
        });
        var missing = await SendAsync(lab, template, variables: TemplateVariables.Empty);
        Assert.Equal((TemplateTestStatus.Unrenderable, TemplateRenderingStatus.MissingVariable, "name"),
            (missing.Status, missing.Rendering!.Status, missing.Rendering.Variable));
        Assert.Equal(TemplateTestStatus.Unrenderable, await Try(variables: Named("a\r\nBcc: x@example.org")));
        Assert.Equal(TemplateTestStatus.SenderNotReady, await Try(sender: Guid.NewGuid()));

        await lab.ExecuteAsync("UPDATE email_senders SET enabled=false");
        Assert.Equal(TemplateTestStatus.SenderNotReady, await Try());
        await lab.ExecuteAsync("UPDATE email_senders SET enabled=true");
        await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{Recipient}','{lab.AdminId}')");
        Assert.Equal(TemplateTestStatus.RecipientSuppressed, await Try());
        await lab.ExecuteAsync("DELETE FROM email_recipient_suppressions");
        await lab.ExecuteAsync($"INSERT INTO email_bounce_holds(tenant_id) VALUES ('{lab.TenantId}')");
        Assert.Equal(TemplateTestStatus.SendingOnHold, await Try());
        await lab.ExecuteAsync("DELETE FROM email_bounce_holds");
        await lab.ExecuteAsync($"INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{lab.TenantId}','suspended')");
        Assert.Equal(TemplateTestStatus.SubscriptionInactive, await Try());
        await lab.ExecuteAsync("DELETE FROM marketplace_subscriptions");
        await lab.ExecuteAsync($"""
            INSERT INTO email_send_tenant_budget(tenant_id,started_at,attempts) VALUES ('{lab.TenantId}',clock_timestamp(),200)
            ON CONFLICT (tenant_id) DO UPDATE SET started_at=clock_timestamp(),attempts=200
            """);
        Assert.Equal(TemplateTestStatus.Throttled, await Try());
        await lab.ExecuteAsync("DELETE FROM email_send_tenant_budget");
        await lab.ExecuteAsync("DELETE FROM email_transport_configurations");
        Assert.Equal(TemplateTestStatus.TransportNotConfigured, await Try());
        Assert.Equal(0, await CountAsync(lab));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_transport_audit"));
    }

    [Fact]
    public async Task Template_tests_and_plain_tests_share_ten_an_hour()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        var plain = new PortalTestSendService(new PostgresMessageQueryStore(lab.Database),
            new DomainAdmissionPolicy(allowTestDomains: true), TimeProvider.System);
        for (var i = 0; i < 9; i++)
            Assert.Equal(TestSendStatus.Enqueued, (await plain.SendAsync(lab.Actor, lab.SenderId, Recipient, Ct)).Status);
        var request = Guid.NewGuid();
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync(lab, template, request)).Status);
        var refused = await SendAsync(lab, template);
        Assert.Equal(TemplateTestStatus.LimitReached, refused.Status);
        Assert.InRange(refused.RetryAfter!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(60));
        // A retry of an accepted request is not another test.
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync(lab, template, request)).Status);
    }

    [Fact]
    public async Task A_draft_that_changed_after_it_was_rendered_is_not_sent()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        var submission = EmailSubmission.TryCreate(lab.SenderId, "sender@mail.test", [Recipient], "Old", "Old", "stale")!;
        var current = (await Templates(lab.Database).GetVersionAsync(lab.Actor, template, 1, Ct)).Version!.Version.Revision;
        var store = new PostgresTemplateTestSendStore(lab.Database);
        var stale = await store.EnqueueAsync(lab.Actor, submission,
            new(template, 1, current - 1, new byte[32]), Ct);
        Assert.Equal(TemplateTestStatus.VersionConflict, stale.Status);
        Assert.Equal(0, await CountAsync(lab));
        Assert.Equal(TemplateTestStatus.Enqueued,
            (await store.EnqueueAsync(lab.Actor, submission, new(template, 1, current, new byte[32]), Ct)).Status);
    }

    [Fact]
    public async Task The_tenant_role_needs_only_the_sender_and_template_test_functions()
    {
        await using var lab = await LabAsync();
        var template = await TemplateAsync(lab);
        var connection = await lab.RoleAsync("rystem_admin_test_sender(uuid,uuid,bigint,uuid), "
            + "rystem_admin_outbox_template_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text,text,uuid,integer,bigint,bytea)");
        var role = new NpgsqlConnectionStringBuilder(connection).Username;
        // As the deployment grants them: the administrator check locks the organization.
        await lab.ExecuteAsync($"""
            GRANT SELECT, UPDATE(name) ON tenants TO {role};
            GRANT SELECT, UPDATE(version) ON administrators TO {role};
            GRANT SELECT ON email_templates, email_template_versions, email_template_contents,
                email_template_senders, email_template_keys TO {role}
            """);
        await using var restricted = TenantDatabase.FromDedicatedSource(NpgsqlDataSource.Create(connection));
        var sent = await Service(restricted).SendAsync(lab.Actor, template, 1, lab.SenderId, Recipient, Named("Ada"),
            Guid.NewGuid(), Ct);
        Assert.Equal(TemplateTestStatus.Enqueued, sent.Status);
        await using var direct = NpgsqlDataSource.Create(connection);
        await using var command = direct.CreateCommand("SELECT count(*) FROM email_outbox");
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync())).SqlState);
    }

    [Fact]
    public async Task An_upgrade_from_schema_58_with_templates_and_mail_adds_the_test_function()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 58);
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, db);
            return await command.ExecuteScalarAsync();
        }
        Guid tenant = Guid.NewGuid(), administrator = Guid.NewGuid();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Existing');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{administrator}','admin','unused',false,0);
            """);
        // Written as schema 58 had them: the template store follows the current schema only.
        var id = Guid.NewGuid();
        await Execute($"""
            INSERT INTO email_templates(tenant_id,id,name,revision) VALUES ('{tenant}','{id}','Kept',1);
            INSERT INTO email_template_versions(tenant_id,template_id,number,revision) VALUES ('{tenant}','{id}',1,1);
            """);

        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        var store = new PostgresAdministratorStore(source);
        await store.MigrateAsync();
        await store.MigrateAsync();
        Assert.True(PostgresAdministratorStore.SchemaVersion >= 59);
        Assert.Equal(1L, await Scalar($"""
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='{schema}' AND p.proname='rystem_admin_outbox_template_test_enqueue' AND p.prosecdef
                AND NOT has_function_privilege('public',p.oid,'EXECUTE')
            """));
        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration059", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Execute(sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        Assert.Equal("Kept", await Scalar($"SELECT name FROM email_templates WHERE id='{id}'"));
    }
}
