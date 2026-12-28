using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MimeKit;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>Sending messages that refer to staged uploads, and what the worker does with them (001-US-02).</summary>
[Collection("DKIM signing")]
public sealed class AttachmentSendTests : PostgresHostFixture
{
    private const string Messages = "/api/email/messages";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<AttachmentLab> LabAsync(params (string Key, string? Value)[] changes) =>
        AttachmentLab.CreateAsync(ScopedConnection, schema, changes);

    private static byte[] Bytes(string text) => Encoding.ASCII.GetBytes(text);

    private static Dictionary<string, object?> Body(AttachmentLab lab, params Guid[] uploads) => new()
    {
        ["senderId"] = lab.Mail.SenderId,
        ["from"] = "sender@mail.test",
        ["recipients"] = new[] { "first@example.org" },
        ["subject"] = "Files",
        ["textBody"] = "See attached",
        ["attachments"] = uploads.Select(x => new { uploadId = x }).ToArray()
    };

    private static HttpRequestMessage Message(AttachmentLab lab, string key, object body, string? secret = null)
    {
        var request = lab.Request(HttpMethod.Post, Messages, secret);
        request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<(int Status, string Body)> PostAsync(AttachmentLab lab, string key, object body,
        string? secret = null, HttpClient? client = null)
    {
        var (status, json, _) = await lab.SendAsync(Message(lab, key, body, secret), client);
        return ((int)status, json.ValueKind == JsonValueKind.Undefined ? "" : json.GetRawText());
    }

    private static async Task<Guid> AcceptedAsync(AttachmentLab lab, string key, object body, HttpClient? client = null,
        bool duplicate = false)
    {
        var (status, text) = await PostAsync(lab, key, body, client: client);
        Assert.True(status == 202, $"{status} {text}");
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(duplicate, json.GetProperty("duplicate").GetBoolean());
        return json.GetProperty("messageId").GetGuid();
    }

    private static Task<long> MessagesAsync(AttachmentLab lab) =>
        lab.Mail.ScalarAsync<long>("SELECT count(*) FROM email_outbox");

    private static Task PolicyAsync(AttachmentLab lab, string scan = "required", int count = 20,
        long perFile = AttachmentPolicy.CeilingBytes, long total = AttachmentPolicy.CeilingBytes) => lab.Mail.ExecuteAsync($"""
        INSERT INTO email_attachment_policies(tenant_id,malware_scan,max_attachments,max_attachment_bytes,max_total_bytes,version)
        VALUES ('{lab.Mail.TenantId}','{scan}',{count},{perFile},{total},1)
        ON CONFLICT (tenant_id) DO UPDATE SET malware_scan='{scan}',max_attachments={count},max_attachment_bytes={perFile},
            max_total_bytes={total},version=email_attachment_policies.version+1
        """);

    private static Task<string> LinksAsync(AttachmentLab lab, Guid message) => lab.Mail.ScalarAsync<string>($"""
        SELECT COALESCE(string_agg(ordinal || ':' || upload_id, ',' ORDER BY ordinal), '')
        FROM email_outbox_attachments WHERE message_id='{message}'
        """);

    [Fact]
    public async Task An_accepted_message_is_linked_to_its_uploads_and_a_repeat_is_recognized()
    {
        await using var lab = await LabAsync();
        var report = await lab.ReadyAsync(Bytes("the report"), "report.pdf", "application/pdf", "a");
        var notes = await lab.ReadyAsync(Bytes("some notes"), "notes été.txt", "text/plain", "b");

        var message = await AcceptedAsync(lab, "one", Body(lab, report, notes));

        Assert.Equal($"1:{report},2:{notes}", await LinksAsync(lab, message));
        Assert.Equal("2:20:3", await lab.Mail.ScalarAsync<string>(
            $"SELECT concat_ws(':',attachment_count,content_bytes,fingerprint_version) FROM email_outbox WHERE id='{message}'"));
        Assert.Equal(message, await AcceptedAsync(lab, "one", Body(lab, report, notes), duplicate: true));
        // The same files uploaded again are the same request.
        var again = await lab.ReadyAsync(Bytes("the report"), "report.pdf", "application/pdf", "c");
        Assert.Equal(message, await AcceptedAsync(lab, "one", Body(lab, again, notes), duplicate: true));
        Assert.Equal((409, """{"code":"idempotency_conflict"}"""), await PostAsync(lab, "one", Body(lab, notes, report)));
        Assert.Equal((409, """{"code":"idempotency_conflict"}"""), await PostAsync(lab, "one", Body(lab, report)));
        // A ready upload may be sent again.
        var second = await AcceptedAsync(lab, "two", Body(lab, report));
        Assert.Equal($"1:{report}", await LinksAsync(lab, second));
        Assert.DoesNotContain(lab.Logs, x => x.Contains("report.pdf") || x.Contains("notes") || x.Contains("the report"));
    }

    [Fact]
    public async Task Every_reference_that_cannot_be_used_is_refused_the_same_way_and_stores_nothing()
    {
        await using var lab = await LabAsync();
        var mine = await lab.ReadyAsync(Bytes("mine"), "mine.txt", "text/plain", "mine");
        var (_, otherKey) = await lab.IssueAsync("Other");
        var theirs = await lab.ReadyAsync(Bytes("theirs"), "theirs.txt", "text/plain", "theirs", otherKey);

        var otherSender = Guid.NewGuid();
        await lab.Mail.ExecuteAsync($"INSERT INTO email_senders(tenant_id,id,domain_id,address) "
            + $"VALUES ('{lab.Mail.TenantId}','{otherSender}','{lab.Mail.DomainId}','other@mail.test')");
        var both = await lab.Mail.Keys.IssueAsync(lab.Mail.Actor, "Both", 30,
            [new("email.send", GrantTarget.Sender, lab.Mail.SenderId), new("email.send", GrantTarget.Sender, otherSender)], Ct);
        var bothSecret = both.Credential!.RevealOnce()!;
        var (status, uploaded, _) = await lab.SendAsync(lab.Upload(Bytes("elsewhere"), "elsewhere.txt", "text/plain",
            "elsewhere", bothSecret, changes: [("Rystem-Sender-Id", otherSender.ToString()), ("Rystem-From", "other@mail.test")]));
        Assert.Equal(HttpStatusCode.Created, status);
        var elsewhere = uploaded.GetProperty("uploadId").GetGuid();
        var ours = await lab.ReadyAsync(Bytes("ours"), "ours.txt", "text/plain", "ours", bothSecret);

        var expired = await lab.ReadyAsync(Bytes("expired"), "expired.txt", "text/plain", "expired");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET expires_at=clock_timestamp() WHERE id='{expired}'");
        var deleted = await lab.ReadyAsync(Bytes("deleted"), "deleted.txt", "text/plain", "deleted");
        await lab.SendAsync(lab.Request(HttpMethod.Delete, $"{AttachmentLab.Uploads}/{deleted}"));
        lab.Clamd.Answer = "stream: Eicar FOUND";
        await lab.SendAsync(lab.Upload(Bytes("infected"), "infected.txt", "text/plain", "infected"));
        var infected = await lab.Mail.ScalarAsync<Guid>("SELECT id FROM email_uploads WHERE state='rejected'");
        lab.Clamd.Answer = "stream: OK";
        var receiving = await lab.ReadyAsync(Bytes("receiving"), "receiving.txt", "text/plain", "receiving");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET state='receiving',envelope=NULL,scan_verdict=NULL WHERE id='{receiving}'");

        // A copy of a usable upload in another organization.
        var tenant = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        await lab.Mail.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Elsewhere');
            INSERT INTO email_uploads(tenant_id,id,key_id,sender_id,idempotency_key,request_sha256,file_name,media_type,
                length,content_sha256,descriptor_sha256,envelope,state,scan_verdict,receive_until,expires_at)
            SELECT '{tenant}','{foreign}',key_id,sender_id,idempotency_key,request_sha256,file_name,media_type,
                length,content_sha256,descriptor_sha256,envelope,state,scan_verdict,receive_until,expires_at
            FROM email_uploads WHERE id='{mine}'
            """);

        var references = new[] { Guid.NewGuid(), foreign, theirs, elsewhere, expired, deleted, infected, receiving };
        for (var i = 0; i < references.Length; i++)
        {
            Assert.Equal((409, """{"code":"upload_unavailable"}"""), await PostAsync(lab, "no-" + i, Body(lab, mine, references[i])));
        }
        Assert.Equal(0, await MessagesAsync(lab));
        Assert.Equal(0, await lab.Mail.ScalarAsync<long>("SELECT count(*) FROM email_outbox_attachments"));
        // Nothing was counted against the sending limits either.
        Assert.Equal(0, await lab.Mail.ScalarAsync<long>("SELECT COALESCE(sum(recipients),0)::bigint FROM email_sending_usage"));
        var (accepted, text) = await PostAsync(lab, "yes", Body(lab, ours), bothSecret);
        Assert.True(accepted == 202, text);
    }

    [Fact]
    public async Task Malformed_attachment_lists_are_bad_requests()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("one"), "one.txt", "text/plain", "one");
        object[] bad =
        [
            "no", new { uploadId = id }, new[] { id }, new object[] { new { uploadId = "nope" } },
            new object[] { new { uploadId = id, name = "x" } }, new object[] { new { } },
            new[] { new { uploadId = id }, new { uploadId = id } },
            Enumerable.Range(0, 21).Select(_ => new { uploadId = Guid.NewGuid() }).ToArray(),
            new object?[] { null }
        ];
        for (var i = 0; i < bad.Length; i++)
        {
            var body = Body(lab);
            body["attachments"] = bad[i];
            var (status, _) = await PostAsync(lab, "bad-" + i, body);
            Assert.True(status == 400, $"{i}: {status}");
        }
        // Nothing attached is no attachment.
        foreach (var (key, value) in new (string, object?)[] { ("empty", Array.Empty<object>()), ("null", null) })
        {
            var body = Body(lab);
            body["attachments"] = value;
            var message = await AcceptedAsync(lab, key, body);
            Assert.Equal("0:1", await lab.Mail.ScalarAsync<string>(
                $"SELECT concat_ws(':',attachment_count,fingerprint_version) FROM email_outbox WHERE id='{message}'"));
        }
    }

    [Fact]
    public async Task The_policy_in_force_decides_about_a_new_message()
    {
        await using var lab = await LabAsync();
        await PolicyAsync(lab, "off");
        var unscanned = await lab.ReadyAsync(Bytes("unscanned"), "unscanned.txt", "text/plain", "unscanned");
        var small = await lab.ReadyAsync(Bytes("12345"), "small.txt", "text/plain", "small");
        var larger = await lab.ReadyAsync(Bytes("1234567890"), "larger.txt", "text/plain", "larger");
        var before = await AcceptedAsync(lab, "before", Body(lab, small, larger));

        const string limit = """{"code":"attachment_limit_exceeded"}""";
        await PolicyAsync(lab, "off", count: 1);
        Assert.Equal((422, limit), await PostAsync(lab, "count", Body(lab, small, larger)));
        await PolicyAsync(lab, "off", perFile: 9);
        Assert.Equal((422, limit), await PostAsync(lab, "file", Body(lab, larger)));
        await PolicyAsync(lab, "off", perFile: 14, total: 14);
        Assert.Equal((422, limit), await PostAsync(lab, "total", Body(lab, small, larger)));
        await PolicyAsync(lab, "off", count: 0);
        Assert.Equal((422, """{"code":"attachments_disabled"}"""), await PostAsync(lab, "disabled", Body(lab, small)));
        await PolicyAsync(lab, "required");
        Assert.Equal((409, """{"code":"attachment_scan_required"}"""), await PostAsync(lab, "scan", Body(lab, unscanned)));
        Assert.Equal(1, await MessagesAsync(lab));
        // What was accepted keeps its attachments, and is still recognized.
        Assert.Equal($"1:{small},2:{larger}", await LinksAsync(lab, before));
        Assert.Equal(before, await AcceptedAsync(lab, "before", Body(lab, small, larger), duplicate: true));
    }

    [Fact]
    public async Task A_repeat_is_answered_after_the_uploads_expired_and_after_the_payload_was_purged()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("kept"), "kept.txt", "text/plain", "kept");
        var message = await AcceptedAsync(lab, "kept", Body(lab, id));
        await lab.Mail.ExecuteAsync("UPDATE email_uploads SET expires_at=clock_timestamp()");

        Assert.Equal(message, await AcceptedAsync(lab, "kept", Body(lab, id), duplicate: true));
        Assert.Equal((409, """{"code":"upload_unavailable"}"""), await PostAsync(lab, "new", Body(lab, id)));

        await lab.Mail.ExecuteAsync("UPDATE email_outbox SET recipients=NULL,subject=NULL,text_body=NULL,"
            + "payload_purged_at=clock_timestamp(),state='sent',completed_at=clock_timestamp()");
        await lab.Mail.ExecuteAsync("UPDATE email_uploads SET state='deleted',file_name=NULL,envelope=NULL,"
            + "content_deleted_at=clock_timestamp()");
        Assert.Equal(message, await AcceptedAsync(lab, "kept", Body(lab, id), duplicate: true));
        Assert.Equal((409, """{"code":"upload_unavailable"}"""), await PostAsync(lab, "new", Body(lab, id)));
        Assert.Equal(1, await MessagesAsync(lab));
    }

    [Fact]
    public async Task A_deployment_without_attachments_refuses_them_and_still_answers_repeats()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("before"), "before.txt", "text/plain", "before");
        var message = await AcceptedAsync(lab, "before", Body(lab, id));
        using var off = lab.Start(("EmailAttachments:Enabled", "false"));

        Assert.Equal(message, await AcceptedAsync(lab, "before", Body(lab, id), off, duplicate: true));
        Assert.Equal((422, """{"code":"attachments_disabled"}"""), await PostAsync(lab, "after", Body(lab, id), client: off));
        Assert.Equal(202, (await PostAsync(lab, "plain", Body(lab), client: off)).Status);
    }

    [Fact]
    public async Task Concurrent_retries_accept_one_message()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("once"), "once.txt", "text/plain", "once");
        await lab.Mail.ExecuteAsync("DELETE FROM email_api_key_ingress_budget");

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var request = Message(lab, "once", Body(lab, id));
            using var response = await lab.Client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }));

        Assert.All(responses, x => Assert.Equal(HttpStatusCode.Accepted, x.StatusCode));
        Assert.Single(responses.Select(x => JsonDocument.Parse(x.Item2).RootElement.GetProperty("messageId").GetGuid()).Distinct());
        Assert.Equal(1, await MessagesAsync(lab));
        Assert.Equal(1, await lab.Mail.ScalarAsync<long>("SELECT count(*) FROM email_outbox_attachments"));
    }

    [Fact]
    public async Task A_templated_message_carries_attachments()
    {
        await using var lab = await LabAsync();
        var templates = new TemplateService(new PostgresTemplateStore(lab.Mail.Database),
            new TemplateCompiler(new MimeKitTemplateHtmlInspector()));
        var template = (await templates.CreateAsync(lab.Mail.Actor, "Invoice", Ct)).Template!.Summary.Id;
        var draft = (await templates.CreateDraftAsync(lab.Mail.Actor, template, 0, null, Ct)).Template!;
        var saved = await templates.SaveDraftAsync(lab.Mail.Actor, template, draft.Versions[0].Revision,
            new("Invoice {{number}}", null, "Invoice {{number}} is attached"), null, Ct);
        await templates.PublishAsync(lab.Mail.Actor, template, saved.Version!.Version.Revision, Ct);
        var functions = await lab.Mail.ScalarAsync<string>($"""
            SELECT string_agg(p.oid::regprocedure::text, ', ') FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox\_template\_%'
            """);
        using var client = lab.Start(("EmailTemplates:Enabled", "true"), ("ConnectionStrings:PostgresEmailOutbox",
            await lab.Mail.RoleAsync(DeliveryLab.EnqueueFunctions + ", " + functions)));
        var file = await lab.ReadyAsync(Bytes("an invoice"), "invoice.pdf", "application/pdf", "invoice");
        var other = await lab.ReadyAsync(Bytes("another one"), "invoice.pdf", "application/pdf", "other");
        Dictionary<string, object?> Templated(Guid upload) => new()
        {
            ["senderId"] = lab.Mail.SenderId, ["from"] = "sender@mail.test", ["recipients"] = new[] { "first@example.org" },
            ["templateId"] = template, ["variables"] = new { number = 7 }, ["attachments"] = new[] { new { uploadId = upload } }
        };

        var message = await AcceptedAsync(lab, "invoice", Templated(file), client);

        Assert.Equal($"1:{file}", await LinksAsync(lab, message));
        Assert.Equal(message, await AcceptedAsync(lab, "invoice", Templated(file), client, duplicate: true));
        Assert.Equal((409, """{"code":"idempotency_conflict"}"""),
            await PostAsync(lab, "invoice", Templated(other), client: client));
        Assert.Equal((409, """{"code":"upload_unavailable"}"""),
            await PostAsync(lab, "missing", Templated(Guid.NewGuid()), client: client));
    }

    [Fact]
    public async Task The_content_filter_judges_names_and_types_but_no_content()
    {
        await using var rspamd = await FakeRspamd.StartAsync();
        await using var lab = await LabAsync(("ContentFilter:Rspamd:Url", rspamd.Url));
        var id = await lab.ReadyAsync(Bytes("confidential bytes"), "payroll été.xlsx",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "payroll");

        await AcceptedAsync(lab, "judged", Body(lab, id));

        var judged = Assert.Single(rspamd.Checks).Message;
        using var parsed = MimeMessage.Load(new MemoryStream(judged));
        var attached = Assert.IsType<MimePart>(Assert.Single(parsed.Attachments));
        Assert.Equal(("payroll été.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
            (attached.ContentDisposition!.FileName, attached.ContentType.MimeType));
        using var content = new MemoryStream();
        attached.Content?.DecodeTo(content);
        Assert.Empty(content.ToArray());
        Assert.Contains("See attached", parsed.TextBody);

        // An attachment does not let a refused message through.
        var body = Body(lab, id);
        body["textBody"] = FakeRspamd.Gtube;
        Assert.Equal((422, """{"code":"content_rejected"}"""), await PostAsync(lab, "spam", body));
        Assert.Equal(1, await MessagesAsync(lab));
    }

    [Fact]
    public async Task The_worker_sends_the_accepted_bytes()
    {
        await using var lab = await LabAsync();
        var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var binary = await lab.ReadyAsync(data, "data.bin", "application/octet-stream", "data");
        var notes = await lab.ReadyAsync(Bytes("notes"), "notes.txt", "text/plain", "notes");
        var message = await AcceptedAsync(lab, "send", Body(lab, binary, notes));
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await worker.Service.RunOnceAsync(Ct));

        using var sent = MimeMessage.Load(new MemoryStream(Assert.Single(peer.Messages)));
        var parts = sent.Attachments.Cast<MimePart>().Select(x =>
        {
            using var content = new MemoryStream();
            x.Content!.DecodeTo(content);
            return (x.FileName, x.ContentType.MimeType, AttachmentLab.Sha256(content.ToArray()));
        }).ToArray();
        Assert.Equal(
            [("data.bin", "application/octet-stream", AttachmentLab.Sha256(data)), ("notes.txt", "text/plain", AttachmentLab.Sha256(Bytes("notes")))],
            parts);
        Assert.Equal(("sent", (string?)null, 1), await lab.Mail.MessageAsync(message));
    }

    [Theory]
    [InlineData("stream: OK", "sent", null, "clean", "ready")]
    [InlineData("stream: Eicar FOUND", "failed", "attachment_rejected", "infected", "rejected")]
    [InlineData(null, "pending", null, "not_scanned", "ready")]
    public async Task A_policy_tightened_after_acceptance_scans_before_the_handoff(string? answer, string state,
        string? failure, string verdict, string upload)
    {
        await using var lab = await LabAsync(("ContentScanner:Clamd:TimeoutSeconds", "3"));
        await PolicyAsync(lab, "off");
        var id = await lab.ReadyAsync(Bytes("later scanned"), "later.txt", "text/plain", "later");
        var message = await AcceptedAsync(lab, "later", Body(lab, id));
        await PolicyAsync(lab, "required");
        lab.Clamd.Answer = answer;
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);

        await worker.Service.RunOnceAsync(Ct);

        Assert.Equal((state, failure), ((await lab.Mail.MessageAsync(message)).State, (await lab.Mail.MessageAsync(message)).Failure));
        Assert.Equal($"{verdict}:{upload}", await lab.Mail.ScalarAsync<string>(
            $"SELECT concat_ws(':',scan_verdict,state) FROM email_uploads WHERE id='{id}'"));
        Assert.Equal(state == "sent" ? 1 : 0, peer.Messages.Count);
        if (answer is null)
            Assert.Equal("scanner_unavailable", (await lab.Mail.UnitAsync(message)).Reason);
        if (failure is not null)
        {
            var (status, body, _) = await lab.SendAsync(lab.Request(HttpMethod.Get, $"{Messages}/{message}"));
            Assert.Equal((HttpStatusCode.OK, "attachment_rejected"), (status, body.GetProperty("failure").GetString()));
            var (_, events, _) = await lab.SendAsync(lab.Request(HttpMethod.Get, $"{Messages}/{message}/events"));
            Assert.Contains("\"attachment_rejected\"", events.GetRawText());
        }
    }

    [Fact]
    public async Task A_lost_answer_to_the_completion_leaves_a_ready_upload_its_file()
    {
        await using var lab = await LabAsync();
        var data = Bytes("kept");
        var (status, _, _) = await lab.SendAsync(lab.Upload(data, "kept.txt", "text/plain", "kept"),
            lab.Faulty(UploadFault.AnswerLost));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);

        var (again, body, _) = await lab.SendAsync(lab.Upload(data, "kept.txt", "text/plain", "kept"));
        Assert.Equal((HttpStatusCode.OK, "ready"), (again, body.GetProperty("state").GetString()));
        var message = await AcceptedAsync(lab, "kept", Body(lab, body.GetProperty("uploadId").GetGuid()));
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await worker.Service.RunOnceAsync(Ct));
        Assert.Single(peer.Messages);
        Assert.Equal("sent", (await lab.Mail.MessageAsync(message)).State);
    }

    [Fact]
    public async Task Content_once_found_infected_is_not_scanned_again_and_never_leaves()
    {
        await using var lab = await LabAsync();
        await PolicyAsync(lab, "off");
        var id = await lab.ReadyAsync(Bytes("twice queued"), "twice.txt", "text/plain", "twice");
        var first = await AcceptedAsync(lab, "first", Body(lab, id));
        var second = await AcceptedAsync(lab, "second", Body(lab, id));
        await PolicyAsync(lab, "required");
        lab.Clamd.Answer = "stream: Eicar FOUND";
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);
        await worker.Service.RunOnceAsync(Ct);

        // Other signatures, or another scanner, would now let it pass.
        lab.Clamd.Answer = "stream: OK";
        lab.Clamd.Received.Clear();
        await worker.Service.RunOnceAsync(Ct);

        foreach (var message in new[] { first, second })
            Assert.Equal(("failed", "attachment_rejected"),
                ((await lab.Mail.MessageAsync(message)).State, (await lab.Mail.MessageAsync(message)).Failure));
        Assert.Empty(lab.Clamd.Received);
        Assert.Empty(peer.Messages);
        Assert.Equal("infected:rejected", await lab.Mail.ScalarAsync<string>(
            $"SELECT concat_ws(':',scan_verdict,state) FROM email_uploads WHERE id='{id}'"));
    }

    [Fact]
    public async Task A_clean_answer_that_arrives_after_an_infected_one_changes_nothing()
    {
        await using var lab = await LabAsync();
        await PolicyAsync(lab, "off");
        var id = await lab.ReadyAsync(Bytes("raced scans"), "raced.txt", "text/plain", "raced");
        await AcceptedAsync(lab, "first", Body(lab, id));
        await AcceptedAsync(lab, "second", Body(lab, id));
        await PolicyAsync(lab, "required");
        IDeliveryStore store = lab.Mail.Store;
        var one = (await store.ClaimAsync([TransportKind.PlatformRelay], Ct))!;
        var other = (await store.ClaimAsync([TransportKind.PlatformRelay], Ct))!;
        var route = (await store.RouteAsync(one.Reference, Ct))!;

        await store.RecordScanAsync(other.Reference, id, true, Ct);
        await store.RecordScanAsync(one.Reference, id, false, Ct);

        Assert.Equal("infected:rejected", await lab.Mail.ScalarAsync<string>(
            $"SELECT concat_ws(':',scan_verdict,state) FROM email_uploads WHERE id='{id}'"));
        Assert.Null(await store.BeginAsync(one.Reference, await lab.Mail.RevisionAsync(), route.Revision, Ct));
    }

    [Fact]
    public async Task A_worker_that_does_not_ask_for_files_is_never_given_a_message_with_them()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("for new workers"), "new.txt", "text/plain", "new");
        var files = await AcceptedAsync(lab, "files", Body(lab, id));
        var plain = await AcceptedAsync(lab, "plain", Body(lab));

        // The claim as the worker of the release before makes it, which would fail a message it cannot write.
        const string before = "SELECT message_id FROM rystem_delivery_claim(ARRAY[1])";
        Assert.Equal(plain, await lab.Mail.ScalarAsync<Guid>(before));
        Assert.Equal(Guid.Empty, await lab.Mail.ScalarAsync<Guid>(before));
        Assert.Equal(("pending", 0), ((await lab.Mail.UnitAsync(files)).State, (await lab.Mail.UnitAsync(files)).Attempts));

        IDeliveryStore store = lab.Mail.Store;
        var lease = (await store.ClaimAsync([TransportKind.PlatformRelay], Ct))!;
        Assert.Equal(files, lease.Reference.MessageId);
    }

    [Fact]
    public async Task A_message_waits_for_room_on_disk_without_spending_an_attempt()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("waits for room"), "room.txt", "text/plain", "room");
        var message = await AcceptedAsync(lab, "files", Body(lab, id));
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer, TimeSpan.FromMilliseconds(200));
        // Other attempts hold the whole spool.
        using (await worker.Spool.ReserveAsync(long.MaxValue, Ct))
            Assert.Equal(DispatchCycleResult.NotStarted, await worker.Service.RunOnceAsync(Ct));

        Assert.Empty(peer.Messages);
        var unit = await lab.Mail.UnitAsync(message);
        Assert.Equal(("pending", 0), (unit.State, unit.Attempts));
        await lab.Mail.MakeDueAsync();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await worker.Service.RunOnceAsync(Ct));
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task A_large_message_with_files_is_read_only_once_its_claim_is_committed()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("beside a long text"), "long.txt", "text/plain", "long");
        var body = Body(lab, id);
        body["textBody"] = string.Concat(Enumerable.Repeat("A long paragraph of the message.\r\n", 900));
        var message = await AcceptedAsync(lab, "files", body);
        // PostgreSQL sends a large row before it commits the statement that made it.
        await lab.Mail.AtClaimCommitAsync("PERFORM pg_sleep(0.5)");
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await worker.Service.RunOnceAsync(Ct));

        Assert.Equal("sent", (await lab.Mail.MessageAsync(message)).State);
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task Stored_content_that_is_gone_never_leaves()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("gone"), "gone.txt", "text/plain", "gone");
        var message = await AcceptedAsync(lab, "gone", Body(lab, id));
        File.Delete(Assert.Single(lab.Objects()));
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);

        Assert.Equal(DispatchCycleResult.RetryRecorded, await worker.Service.RunOnceAsync(Ct));

        Assert.Equal("content_unreadable", (await lab.Mail.UnitAsync(message)).Reason);
        Assert.Equal(0, peer.Connections);
    }

    [Fact]
    public async Task A_relay_that_cannot_take_the_size_ends_the_message_as_too_large()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(new byte[200_000], "big.bin", "application/octet-stream", "big");
        var message = await AcceptedAsync(lab, "big", Body(lab, id));
        await using var peer = new FakeSmtpPeer { Size = 100_000 };
        await using var worker = await Worker.CreateAsync(lab, peer);

        await worker.Service.RunOnceAsync(Ct);

        Assert.Equal(("failed", "message_too_large"), ((await lab.Mail.MessageAsync(message)).State, (await lab.Mail.MessageAsync(message)).Failure));
        var (_, events, _) = await lab.SendAsync(lab.Request(HttpMethod.Get, $"{Messages}/{message}/events"));
        Assert.Contains("\"message_too_large\"", events.GetRawText());
        Assert.Empty(peer.Messages);
    }

    [Fact]
    public async Task The_database_refuses_a_handoff_with_unscanned_content_and_leases_grow_with_it()
    {
        await using var lab = await LabAsync();
        await PolicyAsync(lab, "off");
        var id = await lab.ReadyAsync(Bytes("unscanned"), "unscanned.txt", "text/plain", "unscanned");
        var message = await AcceptedAsync(lab, "unscanned", Body(lab, id));
        // As the largest message would be.
        await lab.Mail.ExecuteAsync($"UPDATE email_outbox SET content_bytes=52428800 WHERE id='{message}'");
        await using var peer = new FakeSmtpPeer();
        await using var worker = await Worker.CreateAsync(lab, peer);
        IDeliveryStore store = lab.Mail.Store;

        var lease = (await store.ClaimAsync([TransportKind.PlatformRelay], Ct))!;
        Assert.InRange(await LeaseSecondsAsync(lab), 310, 320); // 120 s and 1 s for each 256 KiB
        var file = Assert.Single(lease.Attachments);
        Assert.Equal((id, "unscanned.txt", false), (file.UploadId, file.Descriptor.FileName, file.ScanPending));
        var route = (await store.RouteAsync(lease.Reference, Ct))!;
        await PolicyAsync(lab, "required");
        var revision = await lab.Mail.RevisionAsync();
        Assert.Null(await store.BeginAsync(lease.Reference, revision, route.Revision, Ct));
        Assert.False(await store.RecordScanAsync(lease.Reference with { LeaseId = Guid.NewGuid() }, id, false, Ct));
        Assert.False(await store.RecordScanAsync(lease.Reference, Guid.NewGuid(), false, Ct));
        Assert.True(await store.RecordScanAsync(lease.Reference, id, false, Ct));
        Assert.NotNull(await store.BeginAsync(lease.Reference, revision, route.Revision, Ct));
        Assert.InRange(await LeaseSecondsAsync(lab), 770, 780); // 7 min and at most 6 more
    }

    private static async Task<int> LeaseSecondsAsync(AttachmentLab lab) => await lab.Mail.ScalarAsync<int>(
        "SELECT round(extract(epoch FROM lease_until-clock_timestamp()))::integer FROM email_outbox_deliveries");

    [Fact]
    public async Task An_upload_the_cleanup_is_removing_cannot_be_sent_and_one_being_sent_is_not_removed()
    {
        await using var lab = await LabAsync();
        var id = await lab.ReadyAsync(Bytes("raced"), "raced.txt", "text/plain", "raced");
        await using var connection = new NpgsqlConnection(ScopedConnection);
        await connection.OpenAsync();

        // The cleanup has locked the row and is expiring it.
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var expire = new NpgsqlCommand($"UPDATE email_uploads SET state='expired' WHERE id='{id}'", connection);
            await expire.ExecuteNonQueryAsync();
            var sending = PostAsync(lab, "raced", Body(lab, id));
            await Task.Delay(500);
            Assert.False(sending.IsCompleted);
            await transaction.CommitAsync();
            Assert.Equal((409, """{"code":"upload_unavailable"}"""), await sending);
        }

        // A send holds the row: the cleanup passes it by.
        var held = await lab.ReadyAsync(Bytes("held"), "held.txt", "text/plain", "held");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET expires_at=clock_timestamp() WHERE id='{held}'");
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var hold = new NpgsqlCommand($"SELECT 1 FROM email_uploads WHERE id='{held}' FOR SHARE", connection);
            await hold.ExecuteNonQueryAsync();
            var claimed = await lab.Mail.ScalarAsync<long>(
                $"SELECT count(*) FROM rystem_content_retention_claim(100) c WHERE c.upload='{held}'");
            Assert.Equal(0, claimed);
            await transaction.CommitAsync();
        }
    }

    /// <summary>A dispatcher as a host builds it: its own content store, scanner and spool.</summary>
    private sealed class Worker : IAsyncDisposable
    {
        private readonly string spool;

        private Worker(DeliveryService service, OutboundSpool room, string spool) =>
            (Service, Spool, this.spool) = (service, room, spool);

        public DeliveryService Service { get; }
        public OutboundSpool Spool { get; }

        public static Task<Worker> CreateAsync(AttachmentLab lab, FakeSmtpPeer peer, TimeSpan? roomBudget = null)
        {
            var configuration = lab.Configuration;
            var content = ContentStorageConfiguration.Create(configuration, production: false)!;
            var folder = lab.Folder + "-spool-" + Guid.NewGuid().ToString("N");
            var spool = new OutboundSpool(folder);
            var transport = new MailKitEmailTransport(new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls),
                trust: peer.Trust);
            var service = new DeliveryService(lab.Mail.Store, new MimeKitEmailComposer(lab.Mail.Policy, spool),
                lab.Mail.SpooledSigner(spool), transport, lab.Mail.Policy, TimeProvider.System, lab.Mail.Credentials,
                new RelayDestinationRules(true, true), () => 0.5, content: content,
                scanner: ContentScannerConfiguration.Create(configuration), roomBudget: roomBudget);
            return Task.FromResult(new Worker(service, spool, folder));
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(spool)) Directory.Delete(spool, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
