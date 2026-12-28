using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>Staged uploads of the public API (001-US-02, FR-003, FR-008, FR-010, FR-017, 001-AC-04, AC-05).</summary>
[Collection("DKIM signing")]
public sealed class UploadHttpTests : PostgresHostFixture
{
    private static readonly byte[] File = Encoding.ASCII.GetBytes("%PDF-1.7 synthetic attachment content");

    private Task<AttachmentLab> LabAsync(params (string, string?)[] changes) =>
        AttachmentLab.CreateAsync(ScopedConnection, schema, changes);

    private static async Task RefusedAsync(AttachmentLab lab, HttpRequestMessage request, HttpStatusCode status, string? code)
    {
        var (actual, body, response) = await lab.SendAsync(request);
        // A refusal that asks to come back says when.
        if (actual is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            Assert.NotNull(response.Headers.RetryAfter);
        Assert.True(status == actual && (code is null ? body.ValueKind == JsonValueKind.Undefined
                : body.GetRawText() == $"{{\"code\":\"{code}\"}}"),
            $"expected {(int)status} {code}, got {(int)actual} {(body.ValueKind == JsonValueKind.Undefined ? "" : body.GetRawText())}");
    }

    private static async Task<JsonElement> ReadAsync(AttachmentLab lab, Guid id)
    {
        var (status, body, _) = await lab.SendAsync(lab.Request(HttpMethod.Get, $"{AttachmentLab.Uploads}/{id}"));
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    [Fact]
    public async Task A_file_is_stored_encrypted_checked_and_belongs_to_the_key_that_sent_it()
    {
        await using var lab = await LabAsync();
        var (status, body, response) = await lab.SendAsync(lab.Upload(File, "Invoice 1.pdf"));
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(["uploadId", "state", "length", "sha256", "scan", "expiresAt", "duplicate"],
            body.EnumerateObject().Select(x => x.Name));
        var id = body.GetProperty("uploadId").GetGuid();
        Assert.Equal(("ready", (long)File.Length, AttachmentLab.Sha256(File), "clean", false),
            (body.GetProperty("state").GetString(), body.GetProperty("length").GetInt64(), body.GetProperty("sha256").GetString(),
                body.GetProperty("scan").GetString(), body.GetProperty("duplicate").GetBoolean()));
        Assert.InRange(body.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow,
            TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.1));
        Assert.Equal(File, lab.Clamd.Received);
        var stored = System.IO.File.ReadAllBytes(Assert.Single(lab.Objects()));
        Assert.DoesNotContain("synthetic", Encoding.ASCII.GetString(stored), StringComparison.Ordinal);

        // An exact repeat is answered from the record; the body is not looked at.
        var (again, repeated, _) = await lab.SendAsync(lab.Upload(File, "Invoice 1.pdf",
            body: new ByteArrayContent(new byte[File.Length])));
        Assert.Equal(HttpStatusCode.OK, again);
        Assert.Equal((id, true), (repeated.GetProperty("uploadId").GetGuid(), repeated.GetProperty("duplicate").GetBoolean()));
        Assert.Single(lab.Objects());

        var read = await ReadAsync(lab, id);
        Assert.Equal(["uploadId", "state", "length", "sha256", "scan", "expiresAt"], read.EnumerateObject().Select(x => x.Name));
        Assert.Equal("ready", read.GetProperty("state").GetString());
        var (_, other) = await lab.IssueAsync("Other");
        foreach (var target in new[] { id, Guid.NewGuid() })
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
                await RefusedAsync(lab, lab.Request(method, $"{AttachmentLab.Uploads}/{target}",
                    target == id ? other : null), HttpStatusCode.NotFound, null);
        for (var i = 0; i < 2; i++)
        {
            var (deleted, _, _) = await lab.SendAsync(lab.Request(HttpMethod.Delete, $"{AttachmentLab.Uploads}/{id}"));
            Assert.Equal(HttpStatusCode.NoContent, deleted);
        }
        Assert.Equal("deleted", (await ReadAsync(lab, id)).GetProperty("state").GetString());
        // Nothing referred to it, so the same key starts a new upload.
        Assert.NotEqual(id, await lab.ReadyAsync(File, "Invoice 1.pdf"));
        Assert.DoesNotContain(lab.Logs, line => line.Contains("Invoice", StringComparison.Ordinal) ||
            line.Contains("synthetic attachment", StringComparison.Ordinal) || line.Contains(lab.Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Everything_that_can_be_refused_is_refused_before_the_body_is_read()
    {
        await using var lab = await LabAsync();
        var anonymous = lab.Upload(File);
        anonymous.Headers.Authorization = null;
        await RefusedAsync(lab, anonymous, HttpStatusCode.Unauthorized, null);
        await RefusedAsync(lab, lab.Upload(File, secret: "not-a-key"), HttpStatusCode.Unauthorized, null);
        foreach (var (header, value) in new (string, string?)[]
        {
            ("Idempotency-Key", null), ("Idempotency-Key", "two words"), ("Rystem-Sender-Id", null), ("Rystem-Sender-Id", "1"),
            ("Rystem-From", null), ("Rystem-File-Name", null), ("Rystem-File-Name", "a%2Fb"), ("Rystem-File-Name", "%FF"),
            ("Rystem-File-Name", "%2E%2E"), ("Rystem-File-Name", "bad%E2%80%AE"), ("Rystem-File-Name", "a%2"),
            ("Rystem-Content-SHA256", null), ("Rystem-Content-SHA256", "abc")
        })
            await RefusedAsync(lab, lab.Upload(File, changes: [(header, value)]), HttpStatusCode.BadRequest, null);
        foreach (var type in new[] { "multipart/mixed", "message/rfc822", "text/plain; charset=utf-8", "text", null })
            await RefusedAsync(lab, lab.Upload(File, changes: [("Content-Type", type)]),
                HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        var chunked = lab.Upload(File, body: new Unsized(File));
        chunked.Headers.TransferEncodingChunked = true;
        await RefusedAsync(lab, chunked, HttpStatusCode.LengthRequired, null);
        await RefusedAsync(lab, lab.Upload([]), HttpStatusCode.BadRequest, null);
        await RefusedAsync(lab, lab.Upload(File, changes: [("Rystem-From", "other@mail.test")]), HttpStatusCode.Forbidden, null);
        await RefusedAsync(lab, lab.Upload(File, changes: [("Rystem-Sender-Id", Guid.NewGuid().ToString())]),
            HttpStatusCode.Forbidden, null);
        await RefusedAsync(lab, lab.Upload(File, body: new Unsized(File, 52_428_801)),
            HttpStatusCode.RequestEntityTooLarge, "attachment_limit_exceeded");

        await lab.Mail.ExecuteAsync($"INSERT INTO email_attachment_policies(tenant_id,malware_scan,max_attachments,max_attachment_bytes,max_total_bytes,version) "
            + $"VALUES ('{lab.Mail.TenantId}','required',20,10,100,1)");
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.RequestEntityTooLarge, "attachment_limit_exceeded");
        await lab.Mail.ExecuteAsync("UPDATE email_attachment_policies SET max_attachments=0, max_attachment_bytes=100");
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.UnprocessableEntity, "attachments_disabled");
        await lab.Mail.ExecuteAsync("DELETE FROM email_attachment_policies");

        // A full quota: 200 files waiting to be used, then 10 GiB stored.
        await lab.Mail.ExecuteAsync(Rows(lab, "ready", 200, 1));
        var (full, _, response) = await lab.SendAsync(lab.Upload(File));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, true), (full, response.Headers.RetryAfter is not null));
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.ServiceUnavailable, "storage_capacity_exceeded");
        await lab.Mail.ExecuteAsync("DELETE FROM email_uploads");
        await lab.Mail.ExecuteAsync(Rows(lab, "deleted", 205, 52_428_800));
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.ServiceUnavailable, "storage_capacity_exceeded");
        await lab.Mail.ExecuteAsync("DELETE FROM email_uploads");

        var disabled = lab.Start(("EmailAttachments:Enabled", "false"));
        var (off, answer, _) = await lab.SendAsync(lab.Upload(File), disabled);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "attachments_disabled"), (off, answer.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await lab.SendAsync(lab.Request(HttpMethod.Get, $"{AttachmentLab.Uploads}/{Guid.NewGuid()}"), disabled)).Status);
        Assert.Empty(lab.Objects());
        Assert.Equal(0, await lab.CountAsync());
        Assert.Empty(lab.Clamd.Received);
    }

    [Fact]
    public async Task A_refusal_reaches_a_client_that_is_still_sending_the_file()
    {
        await using var lab = await LabAsync();
        var port = lab.Listen();
        // Larger than the limit of every other route. A server that closes the connection while a proxy is still
        // writing makes the proxy answer 502 instead of the refusal.
        var body = new byte[1024 * 1024];
        foreach (var (headers, status) in new[]
        {
            ("Content-Type: application/pdf", 401),
            ($"Authorization: Bearer {lab.Secret}\r\nIdempotency-Key: k\r\nContent-Type: multipart/mixed", 415)
        })
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            Task Write(string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
            await Write($"POST {AttachmentLab.Uploads} HTTP/1.1\r\nHost: localhost\r\n{headers}\r\n"
                + $"Content-Length: {body.Length}\r\n\r\n");
            var reader = new StreamReader(stream, Encoding.ASCII);
            Assert.StartsWith($"HTTP/1.1 {status} ", await reader.ReadLineAsync(), StringComparison.Ordinal);
            await stream.WriteAsync(body);
            await Write("GET /api/email/openapi.json HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            Assert.Contains("HTTP/1.1 200 ", await reader.ReadToEndAsync(), StringComparison.Ordinal);
        }
    }

    private static string Rows(AttachmentLab lab, string state, int count, long length, Guid? key = null) => $"""
        INSERT INTO email_uploads(tenant_id,id,key_id,sender_id,request_sha256,media_type,length,content_sha256,
            descriptor_sha256,envelope,state,scan_verdict,receive_until,expires_at)
        SELECT '{lab.Mail.TenantId}',gen_random_uuid(),'{key ?? lab.KeyId}','{lab.Mail.SenderId}',sha256('a'),'text/plain',{length},
            repeat('a',64),sha256('a'),'\x01','{state}','clean',clock_timestamp(),clock_timestamp()+interval '1 hour'
            FROM generate_series(1,{count})
        """;

    [Fact]
    public async Task Bytes_that_are_not_the_announced_ones_leave_nothing_behind()
    {
        await using var lab = await LabAsync();
        await RefusedAsync(lab, lab.Upload(File, changes: [("Rystem-Content-SHA256", new string('0', 64))]),
            HttpStatusCode.BadRequest, "content_mismatch");
        await RefusedAsync(lab, lab.Upload(File, body: new Unsized(File, File.Length + 3)),
            HttpStatusCode.BadRequest, "content_mismatch");
        // A client that goes away: the test server fails the call, and the server forgets the attempt.
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            lab.SendAsync(lab.Upload(File, body: new Unsized(File, File.Length, fail: true))));
        for (var i = 0; i < 100 && await lab.CountAsync() > 0; i++) await Task.Delay(100);
        Assert.Empty(lab.Objects());
        Assert.Equal(0, await lab.CountAsync());
        await lab.ReadyAsync(File);
    }

    [Fact]
    public async Task One_key_stands_for_one_file_and_one_upload_at_a_time()
    {
        await using var lab = await LabAsync();
        var release = new TaskCompletionSource();
        var slow = lab.SendAsync(lab.Upload(File, body: new Unsized(File, File.Length, until: release.Task)));
        for (var i = 0; i < 100 && await lab.CountAsync("state='receiving'") == 0; i++) await Task.Delay(50);
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.Conflict, "upload_in_progress");
        await RefusedAsync(lab, lab.Upload(File, "other.pdf"), HttpStatusCode.Conflict, "idempotency_conflict");
        release.SetResult();
        Assert.Equal(HttpStatusCode.Created, (await slow).Status);
        await RefusedAsync(lab, lab.Upload(File, type: "text/plain"), HttpStatusCode.Conflict, "idempotency_conflict");
        await RefusedAsync(lab, lab.Upload(Encoding.ASCII.GetBytes("other")), HttpStatusCode.Conflict, "idempotency_conflict");

        // A process that died while receiving: the same request takes over after fifteen minutes.
        await lab.Mail.ExecuteAsync("UPDATE email_uploads SET state='receiving', envelope=NULL, scan_verdict=NULL, "
            + "receive_until=clock_timestamp()");
        await lab.ReadyAsync(File);
        Assert.Equal(1, await lab.CountAsync("idempotency_key IS NULL AND state='deleted'"));
    }

    [Fact]
    public async Task The_scan_policy_decides_and_an_unreachable_scanner_never_accepts()
    {
        await using var lab = await LabAsync();
        lab.Clamd.Answer = "stream: Win.Test.EICAR_HDB-1 FOUND";
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.UnprocessableEntity, "malware_detected");
        Assert.Empty(lab.Objects());
        var id = await lab.Mail.ScalarAsync<Guid>("SELECT id FROM email_uploads");
        Assert.Equal(("rejected", "infected"), await StateAsync(lab, id));
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.UnprocessableEntity, "malware_detected");

        lab.Clamd.Answer = "INSTREAM size limit exceeded. ERROR";
        var (status, body, response) = await lab.SendAsync(lab.Upload(File, idempotency: "second"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "scanner_unavailable", true),
            (status, body.GetProperty("code").GetString(), response.Headers.RetryAfter is not null));
        Assert.Empty(lab.Objects());
        Assert.Equal(1, await lab.CountAsync());

        await lab.Mail.ExecuteAsync($"INSERT INTO email_attachment_policies(tenant_id,malware_scan,max_attachments,max_attachment_bytes,max_total_bytes,version) "
            + $"VALUES ('{lab.Mail.TenantId}','off',20,1000,1000,1)");
        lab.Clamd.Received.Clear();
        var (created, accepted, _) = await lab.SendAsync(lab.Upload(File, idempotency: "second"));
        Assert.Equal((HttpStatusCode.Created, "not_scanned"), (created, accepted.GetProperty("scan").GetString()));
        Assert.Empty(lab.Clamd.Received);
    }

    private static async Task<(string, string)> StateAsync(AttachmentLab lab, Guid id)
    {
        var read = await ReadAsync(lab, id);
        return (read.GetProperty("state").GetString()!, read.GetProperty("scan").GetString()!);
    }

    [Fact]
    public async Task A_store_that_cannot_be_written_is_a_temporary_refusal()
    {
        await using var lab = await LabAsync();
        var file = Path.Combine(Path.GetTempPath(), "rystem-blocked-" + Guid.NewGuid().ToString("N"));
        await System.IO.File.WriteAllTextAsync(file, "not a folder");
        try
        {
            var client = lab.Start(("ContentStorage:Local:Path", Path.Combine(file, "content")));
            var (status, body, response) = await lab.SendAsync(lab.Upload(File), client);
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "content_storage_unavailable", true),
                (status, body.GetProperty("code").GetString(), response.Headers.RetryAfter is not null));
            Assert.Equal(0, await lab.CountAsync("state <> 'deleted'"));
        }
        finally { System.IO.File.Delete(file); }
    }

    [Fact]
    public async Task One_key_and_one_organization_cannot_take_every_upload_place()
    {
        await using var lab = await LabAsync();
        var (_, second) = await lab.IssueAsync("Second");
        var (_, third) = await lab.IssueAsync("Third");
        var release = new TaskCompletionSource();
        var held = new List<Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)>>();
        async Task HoldAsync(string idempotency, string? secret = null)
        {
            held.Add(lab.SendAsync(lab.Upload(File, idempotency: idempotency, secret: secret,
                body: new Unsized(File, File.Length, until: release.Task))));
            for (var i = 0; i < 100 && await lab.CountAsync("state='receiving'") < held.Count; i++) await Task.Delay(50);
            Assert.Equal(held.Count, await lab.CountAsync("state='receiving'"));
        }

        await HoldAsync("a");
        await HoldAsync("b");
        var (status, body, response) = await lab.SendAsync(lab.Upload(File, idempotency: "c"));
        Assert.Equal(((HttpStatusCode)429, "{\"code\":\"upload_concurrency_limit\"}", "5"),
            (status, body.ValueKind == JsonValueKind.Undefined ? "" : body.GetRawText(), response.Headers.RetryAfter?.ToString()));
        await HoldAsync("d", second);
        await HoldAsync("e", second);
        await RefusedAsync(lab, lab.Upload(File, idempotency: "f", secret: third), (HttpStatusCode)429,
            "upload_concurrency_limit");
        Assert.Equal(4, await lab.CountAsync());

        release.SetResult();
        Assert.All(await Task.WhenAll(held), x => Assert.Equal(HttpStatusCode.Created, x.Status));
        await lab.ReadyAsync(File, idempotency: "c");
    }

    [Fact]
    public async Task A_refusal_without_a_reason_of_the_upload_says_when_to_come_back_too()
    {
        await using var lab = await LabAsync();
        async Task<(HttpStatusCode, string?)> AnswerAsync(HttpRequestMessage request, HttpClient client)
        {
            var response = await client.SendAsync(request);
            return (response.StatusCode, response.Headers.RetryAfter?.ToString());
        }
        // Every place is taken, and whoever holds one runs out of time.
        var busy = lab.With(services => services.AddSingleton(new PublicEmailRequestBudget(
            PublicEmailRequestBudget.MaximumConcurrentRequests, PublicEmailRequestBudget.MaximumDuration,
            uploadCapacity: 1, uploadDuration: TimeSpan.FromSeconds(3))));
        var release = new TaskCompletionSource();
        var held = AnswerAsync(lab.Upload(File, body: new Unsized(File, File.Length, until: release.Task)), busy);
        for (var i = 0; i < 100 && await lab.CountAsync("state='receiving'") == 0; i++) await Task.Delay(50);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "1"),
            await AnswerAsync(lab.Upload(File, idempotency: "second"), busy));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "1"), await held);
        release.SetResult();
        // The database gives out.
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "1"),
            await AnswerAsync(lab.Upload(File, idempotency: "third"), lab.Faulty(UploadFault.AnswerLost)));
        // More requests a minute than one address may make.
        for (var i = 0; i < 31; i++)
            await lab.Client.SendAsync(lab.Request(HttpMethod.Get, $"{AttachmentLab.Uploads}/{Guid.NewGuid()}"));
        foreach (var request in new[]
        {
            lab.Upload(File, idempotency: "fourth"),
            lab.Request(HttpMethod.Get, $"{AttachmentLab.Uploads}/{Guid.NewGuid()}"),
            lab.Request(HttpMethod.Delete, $"{AttachmentLab.Uploads}/{Guid.NewGuid()}")
        })
            Assert.Equal((HttpStatusCode.TooManyRequests, "60"), await AnswerAsync(request, lab.Client));
    }

    [Theory]
    [InlineData(100, 1)]           // files waiting
    [InlineData(11, 52_428_800)]   // over 512 MiB of them
    public async Task One_key_cannot_fill_what_its_organization_may_have_waiting(int files, long length)
    {
        await using var lab = await LabAsync();
        var (otherId, other) = await lab.IssueAsync("Other");
        var (_, third) = await lab.IssueAsync("Third");
        await lab.Mail.ExecuteAsync(Rows(lab, "ready", files, length));
        await RefusedAsync(lab, lab.Upload(File), HttpStatusCode.ServiceUnavailable, "storage_capacity_exceeded");
        await lab.ReadyAsync(File, secret: other);

        // Two keys with their shares full: the organization's own limits hold for a third.
        await lab.Mail.ExecuteAsync("DELETE FROM email_uploads");
        await lab.Mail.ExecuteAsync(Rows(lab, "ready", 100, 1));
        await lab.Mail.ExecuteAsync(Rows(lab, "ready", 100, 1, otherId));
        await RefusedAsync(lab, lab.Upload(File, secret: third), HttpStatusCode.ServiceUnavailable,
            "storage_capacity_exceeded");
    }

    [Theory]
    [InlineData(false, 1)] // trickles at half the lowest rate
    [InlineData(true, 8)]  // says nothing: the server of its own would cut in earlier, without a code
    public async Task A_caller_that_sends_too_slowly_is_refused_and_leaves_nothing_behind(bool silent, int patience)
    {
        await using var lab = await LabAsync();
        var port = lab.Listen(services => services.AddSingleton(new PublicEmailRequestBudget(
            PublicEmailRequestBudget.MaximumConcurrentRequests, PublicEmailRequestBudget.MaximumDuration,
            uploadPace: new(1024, TimeSpan.FromSeconds(patience)))));
        var content = new byte[100_000];
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST {AttachmentLab.Uploads} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {lab.Secret}\r\n"
            + $"Idempotency-Key: slow\r\nRystem-Sender-Id: {lab.Mail.SenderId}\r\nRystem-From: sender@mail.test\r\n"
            + $"Rystem-File-Name: slow.bin\r\nRystem-Content-SHA256: {AttachmentLab.Sha256(content)}\r\n"
            + $"Content-Type: application/octet-stream\r\nContent-Length: {content.Length}\r\n\r\n"));
        // A good start buys no long silence. Then half the lowest rate, above what the server itself would cut off.
        if (!silent) await stream.WriteAsync(content.AsMemory(0, 10_000));
        var reader = new StreamReader(stream, Encoding.ASCII);
        var answer = reader.ReadLineAsync();
        for (var i = 0; i < 75 && !answer.IsCompleted; i++)
        {
            if (!silent) await stream.WriteAsync(content.AsMemory(0, 100));
            await Task.WhenAny(answer, Task.Delay(200));
        }
        Assert.True(answer.IsCompleted, "Still receiving after fifteen seconds.");
        Assert.StartsWith("HTTP/1.1 408 ", await answer, StringComparison.Ordinal);
        Assert.Contains("{\"code\":\"upload_too_slow\"}", await reader.ReadToEndAsync(), StringComparison.Ordinal);
        for (var i = 0; i < 100 && await lab.CountAsync() > 0; i++) await Task.Delay(50);
        Assert.Equal(0, await lab.CountAsync());
        Assert.Empty(lab.Objects());
    }

    /// <summary>A body whose announced length is chosen by the test, and that can stop or fail on the way.</summary>
    private sealed class Unsized(byte[] content, long? length = null, Task? until = null, bool fail = false) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(content.AsMemory(0, content.Length / 2));
            await stream.FlushAsync();
            if (until is not null) await until;
            if (fail) throw new IOException("The client went away.");
            await stream.WriteAsync(content.AsMemory(content.Length / 2));
        }

        protected override bool TryComputeLength(out long computed)
        {
            computed = length ?? 0;
            return length is not null;
        }
    }
}
