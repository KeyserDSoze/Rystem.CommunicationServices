using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>The upload limits of the real service (ADR 0282) as a client meets them.</summary>
[Collection(HostCollection.Name)]
public sealed class UploadLimitHostTests : IAsyncLifetime
{
    private ServiceLab lab = null!;

    public async Task InitializeAsync() => lab = await ServiceLab.CreateAsync();

    public async Task DisposeAsync() => await lab.DisposeAsync();

    private EmailMessage Message(string key, params EmailAttachment[] attachments) => new()
    {
        SenderId = lab.SenderId, From = ServiceLab.From, To = ["first@example.org"], Subject = "Synthetic subject",
        TextBody = "Synthetic body", IdempotencyKey = key, Attachments = attachments
    };

    private static EmailAttachment File(string name) => EmailAttachment.FromBytes(name, new byte[12]);

    [Fact]
    public async Task A_key_or_organization_with_all_its_places_taken_is_waited_for()
    {
        var budget = lab.Host.Services.GetRequiredService<PublicEmailRequestBudget>();
        // Two uploads of the key in progress, as another process with it would have.
        var places = new[] { budget.TryUpload(lab.TenantId, lab.KeyId)!, budget.TryUpload(lab.TenantId, lab.KeyId)! };
        var error = await Assert.ThrowsAsync<RystemApiException>(() => lab.Client().SendAsync(Message("busy", File("a.bin"))));
        Assert.Equal((HttpStatusCode.TooManyRequests, RystemErrorCode.UploadConcurrencyLimit, TimeSpan.FromSeconds(5), false),
            (error.StatusCode, error.ErrorCode, error.RetryAfter, error.MayHaveBeenAccepted));
        foreach (var place in places) place.Dispose();

        // Four of the organization, here held for other keys, and freed once the client has been refused.
        places = Enumerable.Range(0, 4).Select(_ => budget.TryUpload(lab.TenantId, Guid.NewGuid())!).ToArray();
        var watch = new Watch { After = status => { if (status == 429) foreach (var place in places) place.Dispose(); } };
        await lab.Client(x => x.MaxAttempts = 4, handlers: watch).SendAsync(Message("waited", File("a.bin")));
        Assert.Equal(["429", "201", "202"], watch.Seen);
    }

    [Fact]
    public async Task A_key_whose_unused_files_fill_its_quota_is_told_so_and_a_message_makes_room()
    {
        var client = lab.Client();
        var sender = new UploadSender(lab.SenderId, ServiceLab.From);
        var first = await client.UploadAsync(sender, File("a.bin"), "first");
        // Ninety-nine more of this key that no message has used: the most one key may hold.
        await lab.ExecuteAsync("""
            INSERT INTO email_uploads
                SELECT (jsonb_populate_record(u, jsonb_build_object('id', gen_random_uuid(), 'idempotency_key', NULL))).*
                FROM email_uploads u, generate_series(1, 99)
            """);
        var error = await Assert.ThrowsAsync<RystemApiException>(() => client.UploadAsync(sender, File("b.bin"), "one-more"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, RystemErrorCode.StorageCapacityExceeded, TimeSpan.FromSeconds(60), false),
            (error.StatusCode, error.ErrorCode, error.RetryAfter, error.MayHaveBeenAccepted));

        await client.SendAsync(Message("uses-one", EmailAttachment.FromUpload(first.UploadId)));
        Assert.Equal(UploadState.Ready, (await client.UploadAsync(sender, File("b.bin"), "one-more")).State);
    }

    // Over a real connection the refusal of a slow file arrives while the file is still being sent, and closes the
    // connection: the client sees the answer or only the broken connection, as the two happen to meet.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_arrived_too_slowly_once_is_sent_again(bool trickling)
    {
        using var server = RealServer();
        var opened = 0;
        // The first opening measures the file; each attempt opens it again.
        await server.Client.SendAsync(Message("slow", Source(trickling, () => ++opened == 2)));
        Assert.Equal(3, server.Watch.Seen.Count);
        Assert.True(server.Watch.Seen.First() is "408" or nameof(HttpRequestException), server.Watch.Seen.First());
        Assert.Equal(["201", "202"], server.Watch.Seen.Skip(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_always_arrives_too_slowly_is_given_up_and_no_message_leaves(bool trickling)
    {
        using var server = RealServer(attempts: 3);
        var opened = 0;
        var error = await Assert.ThrowsAsync<RystemApiException>(() =>
            server.Client.SendAsync(Message("slow", Source(trickling, () => ++opened > 1))));
        // Two attempts when the answers are seen, as many as a call may make when only the connection is.
        Assert.InRange(server.Watch.Seen.Count, 2, 3);
        Assert.All(server.Watch.Seen, x => Assert.True(x is "408" or nameof(HttpRequestException), x));
        Assert.Equal((false, 0), (error.MayHaveBeenAccepted, error.AttachmentIndex));
        Assert.True((error.StatusCode, error.ErrorCode) is (HttpStatusCode.RequestTimeout, RystemErrorCode.UploadTooSlow)
            or (null, RystemErrorCode.None), $"{error.StatusCode} {error.ErrorCode}");
    }

    [Fact]
    public async Task A_refusal_made_before_the_file_is_read_arrives_over_a_real_connection()
    {
        using var server = RealServer(attempts: 1);
        var places = new[] { server.Budget.TryUpload(lab.TenantId, lab.KeyId)!, server.Budget.TryUpload(lab.TenantId, lab.KeyId)! };
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client.UploadAsync(
            new(lab.SenderId, ServiceLab.From), EmailAttachment.FromBytes("a.bin", new byte[4 * 1024 * 1024]), "large"));
        Assert.Equal((HttpStatusCode.TooManyRequests, RystemErrorCode.UploadConcurrencyLimit, TimeSpan.FromSeconds(5)),
            (error.StatusCode, error.ErrorCode, error.RetryAfter));
        foreach (var place in places) place.Dispose();
    }

    private static EmailAttachment Source(bool trickling, Func<bool> slow)
    {
        var content = RandomNumberGenerator.GetBytes(200 * 1024);
        return EmailAttachment.FromStream("a.bin", () => slow() ? new Slow(content, trickling) : new MemoryStream(content));
    }

    /// <summary>The service on a socket, waiting two seconds at most for a silent upload, and a client of it.</summary>
    private Served RealServer(int? attempts = null)
    {
        var certificate = TestCertificate.Create();
        var budget = new PublicEmailRequestBudget(32, TimeSpan.FromSeconds(20),
            uploadPace: new UploadPace(64 * 1024, TimeSpan.FromSeconds(2)));
        var host = lab.Start(builder => builder.ConfigureTestServices(services => services.AddSingleton(budget)));
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        host.StartServer();
        var port = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single()).Port;
        var watch = new Watch
        {
            InnerHandler = lab.FreshWindows(new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, presented, _, _) =>
                    presented?.GetCertHashString() == certificate.GetCertHashString() }
            })
        };
        var options = new RystemClientOptions { BaseAddress = new Uri($"https://localhost:{port}/"), ApiKey = lab.ApiKey };
        options.MaxAttempts = attempts ?? options.MaxAttempts;
        var client = new RystemEmailClient(watch, options);
        return new(client, watch, budget, certificate);
    }

    private sealed record Served(RystemEmailClient Client, Watch Watch, PublicEmailRequestBudget Budget,
        X509Certificate2 Certificate) : IDisposable
    {
        public void Dispose()
        {
            Client.Dispose();
            Certificate.Dispose();
        }
    }

    /// <summary>A source that gives nothing for longer than the service waits, or gives 1 KiB ten times a second.</summary>
    private sealed class Slow(byte[] content, bool trickling) : MemoryStream(content)
    {
        private bool waited;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (trickling) await Task.Delay(100, ct);
            else if (!waited) await Task.Delay(TimeSpan.FromSeconds(4), ct);
            waited = true;
            return await base.ReadAsync(trickling ? buffer[..Math.Min(buffer.Length, 1024)] : buffer, ct);
        }
    }

    private sealed class Watch : DelegatingHandler
    {
        public ConcurrentQueue<string> Seen { get; } = new();
        public Action<int>? After { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                var response = await base.SendAsync(request, ct);
                Seen.Enqueue(((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
                After?.Invoke((int)response.StatusCode);
                return response;
            }
            catch (Exception ex)
            {
                Seen.Enqueue(ex.GetType().Name);
                throw;
            }
        }
    }
}
