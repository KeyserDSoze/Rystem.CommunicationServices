using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Staged uploads and messages with attachments against the real service (010-US-03).</summary>
[Collection(HostCollection.Name)]
public sealed class AttachmentHostTests : IAsyncLifetime
{
    private const string Uploads = "/api/email/uploads";
    private const string Messages = "/api/email/messages";
    private ServiceLab lab = null!;

    public async Task InitializeAsync() => lab = await ServiceLab.CreateAsync();

    public async Task DisposeAsync() => await lab.DisposeAsync();

    private EmailMessage Message(string key, params EmailAttachment[] attachments) => new()
    {
        SenderId = lab.SenderId, From = ServiceLab.From, To = ["first@example.org"], Subject = "Synthetic subject",
        TextBody = "Synthetic body", IdempotencyKey = key, Attachments = attachments
    };

    private static EmailAttachment File(string name, int length = 12) => EmailAttachment.FromBytes(name, new byte[length]);

    private Task<long> Count(string table) => lab.ScalarAsync<long>($"SELECT count(*) FROM {table}");

    private Task Policy(string scan = "required", int attachments = 20, int bytes = 52_428_800) => lab.ExecuteAsync($"""
        INSERT INTO email_attachment_policies(tenant_id,malware_scan,max_attachments,max_attachment_bytes,max_total_bytes,version)
            VALUES ('{lab.TenantId}','{scan}',{attachments},{bytes},52428800,1)
            ON CONFLICT (tenant_id) DO UPDATE SET malware_scan=excluded.malware_scan,
                max_attachments=excluded.max_attachments, max_attachment_bytes=excluded.max_attachment_bytes
        """);

    /// <returns>The digests of the files of the only message, in order.</returns>
    private Task<string> Digests() => lab.ScalarAsync<string>("""
        SELECT string_agg(u.content_sha256, ',' ORDER BY a.ordinal) FROM email_outbox_attachments a
            JOIN email_uploads u ON u.tenant_id=a.tenant_id AND u.id=a.upload_id
        """);

    [Fact]
    public async Task Several_files_from_disk_memory_and_a_stream_arrive_byte_for_byte_in_order()
    {
        var files = new[] { RandomNumberGenerator.GetBytes(3 * 1024 * 1024), RandomNumberGenerator.GetBytes(70_000),
            RandomNumberGenerator.GetBytes(1) };
        var path = Path.Combine(Path.GetTempPath(), "rystem-sdk-" + Guid.NewGuid().ToString("N") + ".bin");
        await System.IO.File.WriteAllBytesAsync(path, files[0]);
        try
        {
            var receipt = await lab.Client().SendAsync(Message("files",
                EmailAttachment.FromFile(path, "application/pdf", "fattura 2026 – né.pdf"),
                EmailAttachment.FromBytes("bytes.bin", files[1]),
                EmailAttachment.FromStream("stream.bin", () => new MemoryStream(files[2]))));
            Assert.False(receipt.Duplicate);
        }
        finally { System.IO.File.Delete(path); }
        Assert.Equal((1L, 3L), (await Count("email_outbox"), await Count("email_uploads")));
        Assert.Equal(string.Join(',', files.Select(x => Convert.ToHexStringLower(SHA256.HashData(x)))), await Digests());
        Assert.Equal("fattura 2026 – né.pdf",
            await lab.ScalarAsync<string>("SELECT file_name FROM email_uploads WHERE media_type='application/pdf'"));
    }

    [Fact]
    public async Task An_operation_interrupted_between_uploads_is_resumed_without_a_second_message()
    {
        var broken = new Intercept(async (request, sent) =>
        {
            await Task.CompletedTask;
            if (request.RequestUri!.AbsolutePath == Uploads && sent == 2) throw new HttpRequestException("Synthetic stop.");
        });
        EmailMessage Operation() => Message("resumed", File("a.bin", 10), File("b.bin", 20));
        var error = await Assert.ThrowsAsync<RystemApiException>(() =>
            lab.Client(x => x.UploadConcurrency = 1, handlers: broken).SendAsync(Operation()));
        Assert.Equal((1, "resumed", false), (error.AttachmentIndex, error.IdempotencyKey, error.MayHaveBeenAccepted));
        Assert.Equal((0L, 1L), (await Count("email_outbox"), await Count("email_uploads")));

        var recorded = new Intercept();
        var receipt = await lab.Client(handlers: recorded).SendAsync(Operation());
        Assert.False(receipt.Duplicate);
        Assert.Contains((Uploads, 200), recorded.Answers);
        Assert.Equal((1L, 2L), (await Count("email_outbox"), await Count("email_uploads")));

        var again = await lab.Client().SendAsync(Operation());
        Assert.Equal((receipt.MessageId, true), (again.MessageId, again.Duplicate));
        Assert.Equal((1L, 2L), (await Count("email_outbox"), await Count("email_uploads")));
    }

    [Fact]
    public async Task Lost_answers_of_an_upload_and_of_the_send_leave_one_upload_and_one_message()
    {
        var lost = new HashSet<string>();
        var fault = new Intercept(after: (request, response) =>
        {
            if (lost.Add(request.RequestUri!.AbsolutePath)) throw new HttpRequestException("Synthetic connection reset.");
        });
        var receipt = await lab.Client(x => x.MaxAttempts = 4, handlers: fault).SendAsync(Message("lost", File("a.bin")));
        Assert.True(receipt.Duplicate);
        Assert.Equal([(Uploads, 201), (Uploads, 200), (Messages, 202), (Messages, 202)], fault.Answers);
        Assert.Equal((1L, 1L), (await Count("email_outbox"), await Count("email_uploads")));
    }

    private async Task<RystemApiException> Refused(EmailMessage message, HttpStatusCode status, RystemErrorCode code,
        int? position, RystemEmailClient? client = null)
    {
        var error = await Assert.ThrowsAsync<RystemApiException>(() =>
            (client ?? lab.Client(x => x.UploadConcurrency = 1)).SendAsync(message));
        Assert.Equal((status, code, position, false), (error.StatusCode, error.ErrorCode, error.AttachmentIndex, error.MayHaveBeenAccepted));
        Assert.Equal(message.IdempotencyKey, error.IdempotencyKey);
        return error;
    }

    [Fact]
    public async Task What_the_service_refuses_names_the_attachment_and_no_message_is_accepted()
    {
        lab.Clamd.Answer = "stream: Eicar-Signature FOUND";
        await Refused(Message("infected", File("a.bin")), HttpStatusCode.UnprocessableEntity, RystemErrorCode.MalwareDetected, 0);
        lab.Clamd.Answer = "stream: broken ERROR";
        var unscanned = await Refused(Message("unscanned", File("a.bin")), HttpStatusCode.ServiceUnavailable,
            RystemErrorCode.ScannerUnavailable, 0);
        Assert.Equal(TimeSpan.FromSeconds(60), unscanned.RetryAfter);
        lab.Clamd.Answer = "stream: OK";

        await Refused(Message("media", File("a.bin"), EmailAttachment.FromBytes("b.bin", new byte[3], "multipart/mixed")),
            HttpStatusCode.UnsupportedMediaType, RystemErrorCode.UnsupportedMediaType, 1);
        await Policy(bytes: 100);
        await Refused(Message("large", File("a.bin"), File("b.bin", 101)), HttpStatusCode.RequestEntityTooLarge,
            RystemErrorCode.AttachmentLimitExceeded, 1);
        await Policy(attachments: 1);
        await Refused(Message("many", File("a.bin"), File("b.bin")), HttpStatusCode.UnprocessableEntity,
            RystemErrorCode.AttachmentLimitExceeded, null);
        await Policy(attachments: 0);
        await Refused(Message("off", File("a.bin")), HttpStatusCode.UnprocessableEntity, RystemErrorCode.AttachmentsDisabled, 0);
        await Policy();
        await Refused(Message("switched-off", File("a.bin")), HttpStatusCode.UnprocessableEntity,
            RystemErrorCode.AttachmentsDisabled, 0, lab.Client(host: lab.Start(null, ("EmailAttachments:Enabled", "false"))));
        await Refused(Message("tampered", File("a.bin")), HttpStatusCode.BadRequest, RystemErrorCode.ContentMismatch, 0,
            lab.Client(handlers: new Intercept(async (request, _) =>
            {
                await Task.CompletedTask;
                request.Headers.Remove("Rystem-Content-SHA256");
                request.Headers.Add("Rystem-Content-SHA256", new string('0', 64));
            })));
        Assert.Equal(0, await Count("email_outbox"));

        await lab.Client().SendAsync(Message("changed", File("a.bin", 5)));
        await Refused(Message("changed", File("a.bin", 6)), HttpStatusCode.Conflict, RystemErrorCode.IdempotencyConflict, 0);
        Assert.Equal(1, await Count("email_outbox"));
    }

    [Fact]
    public async Task An_upload_gone_before_the_send_is_made_again()
    {
        var gone = new Intercept(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == Messages && await Count("email_uploads") == 1)
                await lab.ExecuteAsync("UPDATE email_uploads SET state='deleted'");
        });
        var receipt = await lab.Client(handlers: gone).SendAsync(Message("gone", File("a.bin")));
        Assert.False(receipt.Duplicate);
        Assert.Equal([(Uploads, 201), (Messages, 409), (Uploads, 201), (Messages, 202)], gone.Answers);
        Assert.Equal((1L, 2L), (await Count("email_outbox"), await Count("email_uploads")));
    }

    [Fact]
    public async Task A_file_the_policy_now_wants_checked_is_uploaded_and_checked()
    {
        await Policy(scan: "off");
        var changed = new Intercept(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == Messages) await Policy(scan: "required");
        });
        await lab.Client(handlers: changed).SendAsync(Message("checked", File("a.bin")));
        Assert.Equal([(Uploads, 201), (Messages, 409), (Uploads, 201), (Messages, 202)], changed.Answers);
        Assert.Equal("clean", await lab.ScalarAsync<string>("""
            SELECT u.scan_verdict FROM email_outbox_attachments a
                JOIN email_uploads u ON u.tenant_id=a.tenant_id AND u.id=a.upload_id
            """));
    }

    [Fact]
    public async Task An_upload_made_on_its_own_serves_several_messages_until_it_is_deleted()
    {
        var client = lab.Client();
        var content = RandomNumberGenerator.GetBytes(1000);
        var sender = new UploadSender(lab.SenderId, ServiceLab.From);
        var upload = await client.UploadAsync(sender, EmailAttachment.FromBytes("a.bin", content), "own");
        Assert.Equal((UploadState.Ready, ScanVerdict.Clean, false, 1000L, Convert.ToHexStringLower(SHA256.HashData(content))),
            (upload.State, upload.Scan, upload.Duplicate, upload.Length, upload.Sha256));
        Assert.True(upload.ExpiresAt > DateTimeOffset.UtcNow);
        Assert.True((await client.UploadAsync(sender, EmailAttachment.FromBytes("a.bin", content), "own")).Duplicate);

        var read = await client.GetUploadAsync(upload.UploadId);
        Assert.Equal((upload.UploadId, UploadState.Ready), (read!.UploadId, read.State));
        Assert.Null(await client.GetUploadAsync(Guid.NewGuid()));

        await client.SendAsync(Message("first", EmailAttachment.FromUpload(upload.UploadId)));
        await client.SendAsync(Message("second", EmailAttachment.FromUpload(upload.UploadId)));
        Assert.Equal((2L, 1L), (await Count("email_outbox"), await Count("email_uploads")));

        Assert.True(await client.DeleteUploadAsync(upload.UploadId));
        Assert.True(await client.DeleteUploadAsync(upload.UploadId));
        Assert.Equal(UploadState.Deleted, (await client.GetUploadAsync(upload.UploadId))!.State);
        await Refused(Message("third", EmailAttachment.FromUpload(upload.UploadId)), HttpStatusCode.Conflict,
            RystemErrorCode.UploadUnavailable, null, client);
        // What was accepted keeps its files, and repeating it is still answered.
        Assert.True((await client.SendAsync(Message("first", EmailAttachment.FromUpload(upload.UploadId)))).Duplicate);
        // The service answers 404 once it has cleaned an upload up, as for one that never was.
        Assert.False(await client.DeleteUploadAsync(Guid.NewGuid()));
        await lab.ExecuteAsync("DELETE FROM email_outbox_attachments; DELETE FROM email_uploads");
        Assert.False(await client.DeleteUploadAsync(upload.UploadId));
    }

    [Fact]
    public async Task A_sender_with_an_international_domain_sends_attachments()
    {
        var (sender, key) = await lab.AddSenderAsync("xn--bcher-kva.test", "info@bücher.test");
        var client = lab.Client(x => x.ApiKey = key);
        await client.SendAsync(new()
        {
            SenderId = sender, From = "info@bücher.test", To = ["first@example.org"], Subject = "s", TextBody = "t",
            Attachments = [File("a.bin")]
        });
        Assert.Equal((1L, 1L), (await Count("email_outbox"), await Count("email_outbox_attachments")));
    }

    /// <summary>Watches, and where a test says so disturbs, the requests on their way to the service.</summary>
    private sealed class Intercept(Func<HttpRequestMessage, int, Task>? before = null,
        Action<HttpRequestMessage, HttpResponseMessage>? after = null) : DelegatingHandler
    {
        private int sent;
        public List<(string Path, int Status)> Answers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var number = Interlocked.Increment(ref sent);
            if (before is not null) await before(request, number);
            var response = await base.SendAsync(request, ct);
            lock (Answers) Answers.Add((request.RequestUri!.AbsolutePath, (int)response.StatusCode));
            after?.Invoke(request, response);
            return response;
        }
    }
}
