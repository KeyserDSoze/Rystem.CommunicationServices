using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Templates;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>011-SC-001 and 011-AC-08: the worker sends a templated message as it was rendered at acceptance.</summary>
[Collection("DKIM signing")]
public sealed class TemplateDispatchTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task The_worker_signs_and_delivers_the_accepted_rendering_after_the_template_changed()
    {
        await using var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        var policy = new DomainAdmissionPolicy(allowTestDomains: true);
        var templates = new TemplateService(new PostgresTemplateStore(lab.Database),
            new TemplateCompiler(new MimeKitTemplateHtmlInspector()));
        var id = (await templates.CreateAsync(lab.Actor, "Welcome", Ct)).Template!.Summary.Id;
        var draft = (await templates.CreateDraftAsync(lab.Actor, id, 0, null, Ct)).Template!;
        var saved = await templates.SaveDraftAsync(lab.Actor, id, draft.Versions[0].Revision,
            new("Welcome {{name}}", "<p>Hello {{name}}</p>", null), null, Ct);
        Assert.Equal(DomainStatus.Success,
            (await templates.PublishAsync(lab.Actor, id, saved.Version!.Version.Revision, Ct)).Status);

        var functions = await lab.ScalarAsync<string>($"""
            SELECT string_agg(p.oid::regprocedure::text, ', ') FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox\_%enqueue'
                OR n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox_template\_%'
                OR n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_unsubscribe%'
                OR n.nspname='{schema}' AND p.proname IN ('rystem_api_key_outbox_replay', 'rystem_api_key_content_refused',
                    'rystem_api_key_content_precheck', 'rystem_api_key_upload_resolve')
            """);
        var sendRole = await lab.RoleAsync("rystem_api_key_send_snapshot(uuid,uuid,uuid), rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)");
        await using var authorization = new PostgresApiKeySendAuthorizationStore(sendRole);
        await using var store = new PostgresEmailOutboxStore(await lab.RoleAsync(functions), templates: true);
        await authorization.ValidateAsync(lab.Source, lab.Database, Ct);
        await store.ValidateAsync(lab.Source, lab.Database, Ct);
        var fence = (await new ApiKeySendAuthorizationService(authorization, policy).AuthorizeAsync(
            new AuthenticatedApiKey(lab.TenantId, lab.ApiKey, DateTimeOffset.UtcNow.AddDays(1)), lab.SenderId,
            "sender@mail.test", Ct))!;
        var request = TemplatedSendRequest.TryCreate(lab.SenderId, fence.Address, ["ada@example.org"], null, null, null,
            "dispatch", id, null, TemplateVariables.TryCreate(TemplateValue.Object(
                [new("name", TemplateValue.String("Ada & Co"))])));
        Assert.NotNull(request);
        var sent = await new TemplatedSendService(store, new TemplateCompiler(new MimeKitTemplateHtmlInspector()), policy)
            .SendAsync(fence, request, Ct);
        Assert.Equal((TemplatedSendStatus.Enqueued, 1), (sent.Status, sent.Version));
        var message = sent.MessageId!.Value;
        Assert.Equal(DomainStatus.Success, (await templates.ArchiveAsync(lab.Actor, id,
            (await templates.GetAsync(lab.Actor, id, Ct)).Template!.Summary.Revision, Ct)).Status);

        await using var peer = new FakeSmtpPeer();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        Assert.Equal(("sent", (string?)null, 1), await lab.MessageAsync(message));
        using var delivered = MimeKit.MimeMessage.Load(new MemoryStream(Assert.Single(peer.Messages)));
        Assert.Equal("Welcome Ada & Co", delivered.Subject);
        Assert.Contains("<p>Hello Ada &amp; Co</p>", delivered.HtmlBody);
        Assert.Contains("Hello Ada & Co", delivered.TextBody);
        Assert.Equal("multipart/alternative", delivered.Body!.ContentType.MimeType);
        Assert.Contains("d=mail.test", delivered.Headers["DKIM-Signature"]);
    }
}
