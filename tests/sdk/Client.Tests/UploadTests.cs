using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

public sealed class UploadTests
{
    private const string Uploads = "/api/email/uploads";
    private const string Messages = "/api/email/messages";
    private static readonly byte[] Pdf = "synthetic pdf bytes"u8.ToArray();
    private readonly SteppingClock clock = new(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero));

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string UploadKey(string messageKey, int position) =>
        "u." + Sha(Encoding.UTF8.GetBytes(messageKey + "\n" + position));

    /// <summary>The upload ID answered to a request follows from its key, so that a test can tell which file it was.</summary>
    private static Guid IdFor(string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes(key))[..16]);

    private static HttpResponseMessage Stored(Recorded request, HttpStatusCode status = HttpStatusCode.Created) =>
        FakeServer.Reply(status, $$"""
            {"uploadId":"{{IdFor(request.Headers["Idempotency-Key"])}}","state":"ready","length":{{request.Body.Length}},
             "sha256":"{{request.Headers["Rystem-Content-SHA256"]}}","scan":"clean","expiresAt":"2026-12-29T10:00:00Z",
             "duplicate":{{(status == HttpStatusCode.OK ? "true" : "false")}}}
            """);

    private static HttpResponseMessage Accepted() => FakeServer.Reply(HttpStatusCode.Accepted,
        """{"messageId":"33333333-3333-4333-8333-333333333333","duplicate":false}""");

    private static HttpResponseMessage Refused(HttpStatusCode status, string code) =>
        FakeServer.Reply(status, $$"""{"code":"{{code}}"}""");

    /// <summary>A service that stores every upload and accepts every message, unless the test says otherwise.</summary>
    private static FakeServer Service(Func<Recorded, HttpResponseMessage?>? otherwise = null) => new FakeServer().Then((request, _) =>
        Task.FromResult(otherwise?.Invoke(request) ?? (request.Uri.AbsolutePath == Uploads ? Stored(request) : Accepted())));

    private static EmailMessage With(string? key, params EmailAttachment[] attachments)
    {
        var message = FakeServer.Message();
        return new()
        {
            SenderId = message.SenderId, From = message.From, To = message.To, Subject = message.Subject,
            TextBody = message.TextBody, IdempotencyKey = key, Attachments = attachments
        };
    }

    private static EmailAttachment File(string name = "file.bin") => EmailAttachment.FromBytes(name, Pdf);

    private static string[] Paths(FakeServer server) => server.Requests.Select(x => x.Uri.AbsolutePath).ToArray();

    private static string[] References(Recorded message) =>
        message.Json["attachments"]!.AsArray().Select(x => x!["uploadId"]!.GetValue<string>()).ToArray();

    [Fact]
    public async Task A_file_is_uploaded_with_its_description_before_the_message_names_it()
    {
        var server = Service();
        await server.Client().SendAsync(With("key-1",
            EmailAttachment.FromBytes("résumé (final) 1.pdf", Pdf, "application/pdf")));

        Assert.Equal([Uploads, Messages], Paths(server));
        var upload = server.Requests[0];
        Assert.Equal(HttpMethod.Post, upload.Method);
        Assert.Equal("Bearer " + FakeServer.Key, upload.Headers["Authorization"]);
        Assert.Equal(UploadKey("key-1", 0), upload.Headers["Idempotency-Key"]);
        Assert.Equal("application/pdf", upload.Headers["Content-Type"]);
        Assert.Equal(Pdf.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), upload.Headers["Content-Length"]);
        Assert.Equal("11111111-1111-4111-8111-111111111111", upload.Headers["Rystem-Sender-Id"]);
        Assert.Equal("billing@secret-domain.test", upload.Headers["Rystem-From"]);
        Assert.Equal("r%C3%A9sum%C3%A9%20%28final%29%201.pdf", upload.Headers["Rystem-File-Name"]);
        Assert.Equal(Sha(Pdf), upload.Headers["Rystem-Content-SHA256"]);
        Assert.Equal("100-continue", upload.Headers["Expect"]);
        Assert.Equal(Pdf, upload.Body);
        Assert.Equal([IdFor(UploadKey("key-1", 0)).ToString()], References(server.Requests[1]));
    }

    [Fact]
    public async Task Files_bytes_and_streams_are_read_again_for_every_attempt()
    {
        var path = Path.Combine(Path.GetTempPath(), "rystem-sdk-" + Guid.NewGuid().ToString("N") + ".txt");
        await System.IO.File.WriteAllBytesAsync(path, Pdf);
        try
        {
            var opened = new int[2];
            var refused = new HashSet<string>();
            var server = Service(request => request.Uri.AbsolutePath == Uploads && refused.Add(request.Headers["Idempotency-Key"])
                ? FakeServer.Reply(HttpStatusCode.ServiceUnavailable) : null);
            var attachments = new[]
            {
                EmailAttachment.FromFile(path),
                EmailAttachment.FromStream("forward-only.bin", () => { opened[0]++; return new ForwardOnly(Pdf); }),
                EmailAttachment.FromStream("later.bin", _ => { opened[1]++; return Task.FromResult<Stream>(new ForwardOnly(Pdf)); })
            };
            Assert.Equal(Path.GetFileName(path), attachments[0].FileName);
            Assert.All(attachments, x => Assert.Equal("application/octet-stream", x.MediaType));

            await clock.Run(server.Client(x => { x.MaxAttempts = 2; x.TimeProvider = clock; x.UploadConcurrency = 1; })
                .SendAsync(With("key-1", attachments)));

            Assert.Equal([Uploads, Uploads, Uploads, Uploads, Uploads, Uploads, Messages], Paths(server));
            Assert.All(server.Requests.Take(6), x => Assert.Equal(Pdf, x.Body));
            Assert.Equal([3, 3], opened);
            Assert.Equal(3, References(server.Requests[^1]).Length);
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public async Task A_factory_that_returns_the_same_stream_again_is_refused_and_nothing_is_sent()
    {
        var only = new Undisposable(Pdf);
        var server = Service();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.Client(x => x.MaxAttempts = 4).SendAsync(With("key-1", EmailAttachment.FromStream("a.bin", () => only))));
        Assert.Contains("position 0", error.Message, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("synthetic pdf BYTES")]
    [InlineData("synthetic pdf byte")]
    [InlineData("synthetic pdf bytes and more")]
    public async Task A_file_that_changes_between_reading_and_sending_is_refused(string second)
    {
        var opened = 0;
        var server = Service();
        var changing = EmailAttachment.FromStream("a.bin",
            () => new ForwardOnly(++opened == 1 ? Pdf : Encoding.UTF8.GetBytes(second)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.Client(x => x.MaxAttempts = 4).SendAsync(With("key-1", File(), changing)));
        Assert.Contains("position 1", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, opened);
        Assert.DoesNotContain(Messages, Paths(server));
        Assert.All(server.Requests, x => Assert.Equal(Pdf, x.Body));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_reported_as_it_is_and_not_as_a_network_failure()
    {
        var server = Service();
        var client = server.Client(x => x.MaxAttempts = 4);
        await Assert.ThrowsAsync<FileNotFoundException>(() => client.SendAsync(With("key-1",
            File(), EmailAttachment.FromFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))))));
        Assert.Empty(server.Requests);

        var opened = 0;
        var failing = EmailAttachment.FromStream("a.bin", () => ++opened == 1 ? new ForwardOnly(Pdf) : new Failing());
        await Assert.ThrowsAsync<IOException>(() => client.SendAsync(With("key-2", failing)));
        Assert.Equal(2, opened);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_source_stopped_by_the_time_limit_is_a_timeout_and_is_tried_again()
    {
        var opened = 0;
        var server = Service();
        // The second opening, the first upload request, gives no bytes until it is stopped, and then fails its own way.
        var slow = EmailAttachment.FromStream("a.bin", () => ++opened == 2 ? new Stalling() : new ForwardOnly(Pdf));
        await clock.Run(server.Client(x => { x.MaxAttempts = 2; x.TimeProvider = clock; }).SendAsync(With("key-1", slow)));
        Assert.Equal(3, opened);
        Assert.Equal([Uploads, Messages], Paths(server));
    }

    [Fact]
    public async Task The_message_is_what_it_was_when_the_send_was_called_whatever_is_reused_during_the_uploads()
    {
        List<string> to = ["first@example.org"], cc = ["first-cc@example.org"], bcc = ["first-bcc@example.org"],
            replyTo = ["first-reply@example.org"];
        var variables = new JsonObject { ["name"] = "First" };
        // What a loop that reuses its lists does while the files of the previous message are still being uploaded.
        var server = Service(request =>
        {
            if (request.Uri.AbsolutePath != Uploads) return null;
            to[0] = cc[0] = bcc[0] = replyTo[0] = "next@example.org";
            variables["name"] = "Next";
            return null;
        });
        var message = FakeServer.Message();
        await server.Client().SendAsync(new()
        {
            SenderId = message.SenderId, From = message.From, To = to, Cc = cc, Bcc = bcc, ReplyTo = replyTo,
            Template = new(Guid.NewGuid()) { Variables = variables }, Attachments = [File()]
        });

        var sent = server.Requests[^1].Json;
        Assert.Equal(["first@example.org", "first-cc@example.org", "first-bcc@example.org", "first-reply@example.org"],
            new[] { "recipients", "cc", "bcc", "replyTo" }.Select(x => sent[x]![0]!.GetValue<string>()).ToArray());
        Assert.Equal("First", sent["variables"]!["name"]!.GetValue<string>());
        Assert.Single(sent["attachments"]!.AsArray());
    }

    [Fact]
    public async Task What_cannot_be_sent_is_refused_before_anything_is()
    {
        var server = Service();
        var client = server.Client();
        var id = Guid.NewGuid();
        foreach (var message in new[]
        {
            With("k", File(), EmailAttachment.FromStream("empty.bin", () => new MemoryStream())),
            With("k", Enumerable.Range(0, 21).Select(x => File()).ToArray()),
            With("k", EmailAttachment.FromUpload(id), EmailAttachment.FromUpload(id)),
            With("k", File(), null!),
            With("k", File("broken \ud800.bin")),
            new EmailMessage
            {
                SenderId = Guid.NewGuid(), From = "döner@example.org", To = ["a@example.org"], Subject = "s", TextBody = "t",
                Attachments = [File()]
            }
        })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SendAsync(message));
        Assert.Empty(server.Requests);

        Assert.Throws<ArgumentException>(() => EmailAttachment.FromBytes("a", ReadOnlyMemory<byte>.Empty));
        Assert.Throws<ArgumentException>(() => EmailAttachment.FromBytes(" ", Pdf));
        Assert.Throws<ArgumentException>(() => EmailAttachment.FromFile(""));
        Assert.Throws<ArgumentException>(() => EmailAttachment.FromUpload(Guid.Empty));
        foreach (var type in new[] { "", "pdf", "text/plain; charset=utf-8", "text/plain\r\nX: y", "a b/c" })
            Assert.Throws<ArgumentException>(() => EmailAttachment.FromBytes("a", Pdf, type));
    }

    [Fact]
    public async Task An_international_sender_domain_travels_in_its_ASCII_form_in_the_upload_header()
    {
        var server = Service();
        var client = server.Client();
        var message = new EmailMessage
        {
            SenderId = Guid.NewGuid(), From = "info@bücher.example", To = ["a@example.org"], Subject = "s", TextBody = "t",
            Attachments = [File()]
        };
        await client.SendAsync(message);
        Assert.Equal("info@xn--bcher-kva.example", server.Requests[0].Headers["Rystem-From"]);
        Assert.Equal("info@bücher.example", server.Requests[1].Json["from"]!.GetValue<string>());

        var sender = new UploadSender(Guid.NewGuid(), "info@bücher.example");
        Assert.Equal("info@bücher.example", sender.From);
        await client.UploadAsync(sender, File(), "own");
        Assert.Equal("info@xn--bcher-kva.example", server.Requests[^1].Headers["Rystem-From"]);
        // What cannot travel is still refused: a local part that is not ASCII, and anything that would break the header.
        foreach (var from in new[] { "döner@example.org", "a@example.org\r\nX: y", "a@bü\ncher.example", "bücher", "a@bücher..example" })
            Assert.Throws<ArgumentException>(() => new UploadSender(Guid.NewGuid(), from));
    }

    [Fact]
    public async Task Uploads_run_a_few_at_a_time_and_are_referred_to_in_the_order_given()
    {
        int running = 0, most = 0;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new FakeServer().Then(async (request, ct) =>
        {
            if (request.Uri.AbsolutePath != Uploads) return Accepted();
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            if (now == 2) together.TrySetResult();
            await together.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            // The first file takes longest, so that it finishes after later ones.
            await Task.Delay(request.Headers["Rystem-File-Name"] == "0" ? 150 : 10, ct);
            Interlocked.Decrement(ref running);
            return Stored(request);
        });
        await server.Client().SendAsync(With("key-1", Enumerable.Range(0, 5).Select(x => File($"{x}")).ToArray()));
        Assert.Equal(2, most);
        Assert.Equal(Enumerable.Range(0, 5).Select(x => IdFor(UploadKey("key-1", x)).ToString()),
            References(server.Requests[^1]));
    }

    [Fact]
    public async Task All_the_calls_of_a_client_share_the_places_of_uploads()
    {
        int running = 0, most = 0;
        var two = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new FakeServer().Then(async (request, ct) =>
        {
            if (request.Uri.AbsolutePath != Uploads) return Accepted();
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            if (now == 2) two.TrySetResult();
            await two.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            // Long enough for a third to arrive, if nothing held it back.
            await Task.Delay(50, ct);
            Interlocked.Decrement(ref running);
            return Stored(request);
        });
        var client = server.Client(x => x.UploadConcurrency = 4);
        var files = Enumerable.Range(0, 6).Select(x => File($"{x}")).ToArray();
        var sender = new UploadSender(Guid.NewGuid(), "a@example.org");
        await Task.WhenAll(client.SendAsync(With("one", files)), client.SendAsync(With("two", files)),
            client.UploadAsync(sender, File(), "own"), client.UploadAsync(sender, File(), "other"));
        // The service refuses a third upload of one key: more than two asked for are two.
        Assert.Equal(2, most);
        Assert.Throws<ArgumentOutOfRangeException>(() => server.Client(x => x.UploadConcurrency = 0));
    }

    [Fact]
    public async Task Many_sends_do_not_fill_the_quota_of_files_no_message_has_used_yet()
    {
        var waiting = new ConcurrentDictionary<string, bool>();
        var server = new FakeServer().Then(async (request, ct) =>
        {
            await Task.Delay(1, ct);
            if (request.Uri.AbsolutePath != Uploads)
            {
                foreach (var reference in References(request)) waiting.TryRemove(reference, out _);
                return Accepted();
            }
            // As the service does for one key, with 100 files; here ten.
            if (waiting.Count >= 10) return Refused(HttpStatusCode.ServiceUnavailable, "storage_capacity_exceeded");
            waiting[IdFor(request.Headers["Idempotency-Key"]).ToString()] = true;
            return Stored(request);
        });
        var client = server.Client();
        var receipts = await Task.WhenAll(Enumerable.Range(0, 30)
            .Select(x => client.SendAsync(With($"key-{x}", File("a"), File("b"), File("c")))));
        Assert.Equal(30, receipts.Length);
        Assert.Empty(waiting);
    }

    [Fact]
    public async Task Waiting_for_a_place_does_not_count_against_the_time_of_an_operation()
    {
        var server = new FakeServer().Then(async (request, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(40), clock, ct);
            return Stored(request);
        });
        var client = server.Client(x =>
        {
            x.UploadConcurrency = 1;
            x.RequestTimeout = x.OperationTimeout = TimeSpan.FromSeconds(60);
            x.TimeProvider = clock;
        });
        var sender = new UploadSender(Guid.NewGuid(), "a@example.org");
        var start = clock.GetUtcNow();
        await clock.Run(Task.WhenAll(client.UploadAsync(sender, File(), "one"), client.UploadAsync(sender, File(), "two")));
        Assert.Equal(80, (clock.GetUtcNow() - start).TotalSeconds, 0.01);
    }

    [Fact]
    public async Task Cancelling_while_waiting_for_a_place_accepted_nothing()
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new FakeServer().Then(async (request, ct) =>
        {
            holding.TrySetResult();
            await release.Task.WaitAsync(ct);
            return request.Uri.AbsolutePath == Uploads ? Stored(request) : Accepted();
        });
        var client = server.Client(x => x.UploadConcurrency = 1);
        var first = client.SendAsync(With("one", File()));
        await holding.Task;
        using var cancel = new CancellationTokenSource();
        var second = client.SendAsync(With("two", File()), cancel.Token);
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAsync<RystemOperationCanceledException>(() => second);
        Assert.Equal(("two", false), (error.IdempotencyKey, error.MayHaveBeenAccepted));
        release.SetResult();
        await first;
        Assert.Equal([Uploads, Messages], Paths(server));
    }

    [Theory]
    // The edge: no code, about when to come back. The application: the key or organization holds all its places.
    [InlineData(null, "5", 5.0, 6.0, 8.0, 12.0)]
    [InlineData("upload_concurrency_limit", "5", 5.0, 6.0, 8.0, 12.0)]
    [InlineData(null, null, 4.0, 6.0, 8.0, 12.0)]
    // The request rate of the source: what is asked is longer than any wait of the client.
    [InlineData(null, "60", 60.0, 60.0, 60.0, 60.0)]
    public async Task An_upload_refused_for_want_of_a_place_waits_longer_each_time(string? code, string? retryAfter,
        double first, double firstAtMost, double second, double secondAtMost)
    {
        var times = new List<DateTimeOffset>();
        var server = Service(request =>
        {
            if (request.Uri.AbsolutePath != Uploads) return null;
            times.Add(clock.GetUtcNow());
            if (times.Count == 3) return null;
            var body = code is null ? null : $$"""{"code":"{{code}}"}""";
            return retryAfter is null ? FakeServer.Reply(HttpStatusCode.TooManyRequests, body)
                : FakeServer.Reply(HttpStatusCode.TooManyRequests, body, ("Retry-After", retryAfter));
        });
        await clock.Run(server.Client(x => { x.MaxAttempts = 4; x.TimeProvider = clock; }).SendAsync(With("key-1", File())));
        Assert.InRange((times[1] - times[0]).TotalSeconds, first, firstAtMost);
        Assert.InRange((times[2] - times[1]).TotalSeconds, second, secondAtMost);
    }

    [Theory]
    [InlineData(408, "upload_too_slow", null, RystemErrorCode.UploadTooSlow, 2)]
    [InlineData(503, "storage_capacity_exceeded", "60", RystemErrorCode.StorageCapacityExceeded, 2)]
    [InlineData(503, "content_storage_unavailable", "60", RystemErrorCode.ContentStorageUnavailable, 4)]
    [InlineData(503, "scanner_unavailable", "60", RystemErrorCode.ScannerUnavailable, 4)]
    [InlineData(429, "upload_concurrency_limit", "5", RystemErrorCode.UploadConcurrencyLimit, 4)]
    [InlineData(429, null, "5", RystemErrorCode.None, 4)]
    public async Task How_often_a_refused_upload_is_tried_depends_on_what_refused_it(int status, string? code,
        string? retryAfter, RystemErrorCode expected, int attempts)
    {
        var server = new FakeServer().Then((_, _) =>
        {
            var body = code is null ? null : $$"""{"code":"{{code}}"}""";
            return Task.FromResult(retryAfter is null ? FakeServer.Reply((HttpStatusCode)status, body)
                : FakeServer.Reply((HttpStatusCode)status, body, ("Retry-After", retryAfter)));
        });
        var client = server.Client(x => { x.MaxAttempts = 4; x.TimeProvider = clock; });
        var error = await Assert.ThrowsAsync<RystemApiException>(() => clock.Run(client.UploadAsync(
            new(Guid.NewGuid(), "a@example.org"), File(), "own")));
        Assert.Equal((expected, attempts, "own"), (error.ErrorCode, server.Requests.Count, error.IdempotencyKey));
        // Nothing of these stored the file, except where a 503 names no cause.
        Assert.False(error.MayHaveBeenAccepted);
    }

    [Fact]
    public async Task Without_a_key_the_upload_keys_follow_the_one_made_for_the_call()
    {
        var server = Service();
        var client = server.Client();
        var first = await client.SendAsync(With(null, File()));
        var second = await client.SendAsync(With(null, File()));
        Assert.NotEqual(first.IdempotencyKey, second.IdempotencyKey);
        Assert.Equal(UploadKey(first.IdempotencyKey, 0), server.Requests[0].Headers["Idempotency-Key"]);
        Assert.Equal(UploadKey(second.IdempotencyKey, 0), server.Requests[2].Headers["Idempotency-Key"]);
    }

    [Fact]
    public async Task A_refused_upload_names_the_attachment_and_stops_the_others()
    {
        var server = new FakeServer().Then(async (request, ct) =>
        {
            if (request.Headers["Rystem-File-Name"] == "infected.bin") return Refused(HttpStatusCode.UnprocessableEntity, "malware_detected");
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client(x => x.MaxAttempts = 4)
            .SendAsync(With("key-1", File("slow.bin"), File("infected.bin"), File("other.bin"))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, RystemErrorCode.MalwareDetected, 1),
            (error.StatusCode, error.ErrorCode, error.AttachmentIndex));
        Assert.Equal(("key-1", false), (error.IdempotencyKey, error.MayHaveBeenAccepted));
        Assert.DoesNotContain(Messages, Paths(server));
    }

    [Theory]
    [InlineData(503, "scanner_unavailable", 201)]
    [InlineData(503, "content_storage_unavailable", 201)]
    [InlineData(503, "storage_capacity_exceeded", 201)]
    [InlineData(409, "upload_in_progress", 200)]
    public async Task An_upload_is_repeated_with_the_same_key_and_bytes(int refusal, string code, int then)
    {
        var first = true;
        var server = Service(request =>
        {
            if (request.Uri.AbsolutePath != Uploads) return null;
            var answer = first ? Refused((HttpStatusCode)refusal, code) : Stored(request, (HttpStatusCode)then);
            first = false;
            return answer;
        });
        await clock.Run(server.Client(x => { x.MaxAttempts = 4; x.TimeProvider = clock; }).SendAsync(With("key-1", File())));
        Assert.Equal([Uploads, Uploads, Messages], Paths(server));
        Assert.Equal(server.Requests[0].Headers["Idempotency-Key"], server.Requests[1].Headers["Idempotency-Key"]);
        Assert.Equal(server.Requests[0].Body, server.Requests[1].Body);
    }

    [Fact]
    public async Task Cancelling_during_an_upload_says_that_nothing_was_accepted()
    {
        using var cancel = new CancellationTokenSource();
        var server = new FakeServer().Then(async (_, ct) =>
        {
            cancel.CancelAfter(20);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var error = await Assert.ThrowsAsync<RystemOperationCanceledException>(() =>
            server.Client().SendAsync(With("key-1", File(), File(), File()), cancel.Token));
        Assert.Equal(("key-1", false, cancel.Token), (error.IdempotencyKey, error.MayHaveBeenAccepted, error.CancellationToken));
    }

    [Fact]
    public async Task A_reference_the_service_cannot_use_is_uploaded_once_more_with_the_same_keys()
    {
        var sends = 0;
        var server = Service(request => request.Uri.AbsolutePath == Messages && ++sends == 1
            ? Refused(HttpStatusCode.Conflict, "upload_unavailable") : null);
        await server.Client().SendAsync(With("key-1", File()));
        Assert.Equal([Uploads, Messages, Uploads, Messages], Paths(server));
        Assert.Equal(server.Requests[0].Headers["Idempotency-Key"], server.Requests[2].Headers["Idempotency-Key"]);
        Assert.Equal(["key-1", "key-1"], new[] { 1, 3 }.Select(x => server.Requests[x].Headers["Idempotency-Key"]));

        server = Service(request => request.Uri.AbsolutePath == Messages
            ? Refused(HttpStatusCode.Conflict, "upload_unavailable") : null);
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(With("key-2", File())));
        Assert.Equal((RystemErrorCode.UploadUnavailable, false), (error.ErrorCode, error.MayHaveBeenAccepted));
        Assert.Equal([Uploads, Messages, Uploads, Messages], Paths(server));
    }

    [Fact]
    public async Task A_file_that_now_has_to_be_checked_is_uploaded_as_a_new_one()
    {
        var sends = 0;
        var server = Service(request => request.Uri.AbsolutePath == Messages && ++sends == 1
            ? Refused(HttpStatusCode.Conflict, "attachment_scan_required") : null);
        await server.Client().SendAsync(With("key-1", File()));
        Assert.Equal([Uploads, Messages, Uploads, Messages], Paths(server));
        Assert.Equal(UploadKey("key-1", 0) + ".scan", server.Requests[2].Headers["Idempotency-Key"]);
        Assert.Equal([IdFor(UploadKey("key-1", 0) + ".scan").ToString()], References(server.Requests[3]));
    }

    [Fact]
    public async Task An_upload_made_before_is_named_without_being_sent_again()
    {
        var id = Guid.NewGuid();
        var server = Service();
        await server.Client().SendAsync(With("key-1", EmailAttachment.FromUpload(id), File()));
        Assert.Equal([Uploads, Messages], Paths(server));
        Assert.Equal(UploadKey("key-1", 1), server.Requests[0].Headers["Idempotency-Key"]);
        Assert.Equal([id.ToString(), IdFor(UploadKey("key-1", 1)).ToString()], References(server.Requests[1]));

        // There is nothing to upload again.
        server = Service(_ => Refused(HttpStatusCode.Conflict, "upload_unavailable"));
        await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(With("key-2", EmailAttachment.FromUpload(id))));
        Assert.Equal([Messages], Paths(server));
    }

    [Fact]
    public async Task Uploads_can_be_made_read_and_deleted_on_their_own()
    {
        var id = Guid.NewGuid();
        var view = $$"""
            {"uploadId":"{{id}}","state":"ready","length":19,"sha256":"{{Sha(Pdf)}}","scan":"not_scanned",
             "expiresAt":"2026-12-29T10:00:00Z"}
            """;
        var server = new FakeServer().Then((request, _) => Task.FromResult(Stored(request, HttpStatusCode.OK)))
            .Then(HttpStatusCode.OK, view).Then(HttpStatusCode.NotFound).Then(HttpStatusCode.NoContent)
            .Then(HttpStatusCode.NotFound).Then(HttpStatusCode.Forbidden);
        IRystemUploadClient client = server.Client();
        var sender = new UploadSender(Guid.Parse("11111111-1111-4111-8111-111111111111"), "billing@secret-domain.test");

        var made = await client.UploadAsync(sender, File(), "invoice-1");
        Assert.Equal((IdFor("invoice-1"), UploadState.Ready, ScanVerdict.Clean, true, 19L),
            (made.UploadId, made.State, made.Scan, made.Duplicate, made.Length));
        var read = (await client.GetUploadAsync(id))!;
        Assert.Equal((id, ScanVerdict.NotScanned, "not_scanned", Sha(Pdf), false),
            (read.UploadId, read.Scan, read.RawScan, read.Sha256, read.Duplicate));
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero), read.ExpiresAt);
        Assert.Null(await client.GetUploadAsync(Guid.NewGuid()));
        Assert.True(await client.DeleteUploadAsync(id));
        // One the service has cleaned up is not an error: there is nothing left to delete.
        Assert.False(await client.DeleteUploadAsync(id));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Assert.ThrowsAsync<RystemApiException>(() => client.DeleteUploadAsync(id))).StatusCode);

        Assert.Equal([HttpMethod.Post, HttpMethod.Get, HttpMethod.Get, HttpMethod.Delete, HttpMethod.Delete, HttpMethod.Delete],
            server.Requests.Select(x => x.Method));
        Assert.Equal($"{Uploads}/{id}", server.Requests[1].Uri.AbsolutePath);
        await Assert.ThrowsAsync<ArgumentException>(() => client.UploadAsync(sender, EmailAttachment.FromUpload(id), "k"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.UploadAsync(sender, File(), "not a key"));
        Assert.Equal(6, server.Requests.Count);
    }

    [Fact]
    public async Task A_repeated_send_that_fails_at_an_upload_speaks_of_itself_not_of_the_earlier_one()
    {
        var down = false;
        var server = Service(request => down && request.Uri.AbsolutePath == Uploads
            ? FakeServer.Reply(HttpStatusCode.ServiceUnavailable) : null);
        var client = server.Client();
        await client.SendAsync(With("key-1", File()));
        down = true;
        var error = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(With("key-1", File())));
        // The message of this key was accepted before, which this call cannot know.
        Assert.Equal((false, "key-1", 0), (error.MayHaveBeenAccepted, error.IdempotencyKey, error.AttachmentIndex));
    }

    [Fact]
    public async Task A_cancelled_or_refused_upload_on_its_own_carries_its_own_key()
    {
        var sender = new UploadSender(Guid.NewGuid(), "a@example.org");
        var refused = await Assert.ThrowsAsync<RystemApiException>(() => Service(_ =>
            Refused(HttpStatusCode.Conflict, "idempotency_conflict")).Client().UploadAsync(sender, File(), "mine"));
        Assert.Equal(("mine", RystemErrorCode.IdempotencyConflict, null), (refused.IdempotencyKey, refused.ErrorCode, refused.AttachmentIndex));
    }

    [Theory]
    [InlineData(1, 300, 46.0)]
    [InlineData(1, 32, 32.0)]
    [InlineData(50, 300, 300.0)]
    public async Task An_upload_has_the_time_the_service_gives_its_size_up_to_the_longest_allowed(int mebibytes, int longest,
        double expected)
    {
        var server = new FakeServer().Then(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var start = clock.GetUtcNow();
        var client = server.Client(x =>
        {
            x.UploadTimeout = TimeSpan.FromSeconds(longest);
            x.OperationTimeout = TimeSpan.FromHours(1);
            x.TimeProvider = clock;
        });
        await Assert.ThrowsAsync<RystemApiException>(() => clock.Run(client.UploadAsync(
            new(Guid.NewGuid(), "a@example.org"), EmailAttachment.FromBytes("a", new byte[mebibytes * 1024 * 1024]), "k")));
        Assert.Equal(expected, (clock.GetUtcNow() - start).TotalSeconds, 0.01);
    }

    [Fact]
    public async Task Nothing_about_a_file_appears_in_errors_or_text()
    {
        var secret = EmailAttachment.FromBytes("secret-salary.pdf", Pdf);
        var server = Service(_ => Refused(HttpStatusCode.UnprocessableEntity, "attachments_disabled"));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(With("key-1", secret)));
        var upload = new UploadSender(Guid.NewGuid(), "ada@private.test");
        foreach (var text in new[] { error.ToString(), secret.ToString()!, upload.ToString()! })
            foreach (var value in new[] { "secret-salary", "private.test", "secret-domain" })
                Assert.DoesNotContain(value, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Dependency_injection_gives_one_client_for_both_interfaces()
    {
        var services = new ServiceCollection();
        services.AddRystemEmailClient(o => { o.BaseAddress = FakeServer.Address; o.ApiKey = FakeServer.Key; });
        using var provider = services.BuildServiceProvider();
        Assert.Same(provider.GetRequiredService<IRystemEmailClient>(), provider.GetRequiredService<IRystemUploadClient>());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    private sealed class ForwardOnly(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }

    private sealed class Undisposable(byte[] content) : MemoryStream(content)
    {
        protected override void Dispose(bool disposing) { }
    }

    private sealed class Stalling : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { throw new IOException("Synthetic: the source was stopped."); }
            return 0;
        }
    }

    private sealed class Failing : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Synthetic disk failure.");
        public override int Read(Span<byte> buffer) => throw new IOException("Synthetic disk failure.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            throw new IOException("Synthetic disk failure.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            throw new IOException("Synthetic disk failure.");
    }
}
