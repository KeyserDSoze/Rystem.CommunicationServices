using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

internal enum UploadFault { AnswerLost, NeverArrived, DatabaseGone }

/// <summary>The upload store with a database that fails at the completion: it commits and the answer is lost, the
/// request never arrives, or it is gone from then on.</summary>
internal sealed class FaultyUploads(IUploadStore inner, UploadFault fault) : IUploadStore
{
    public async Task<bool> CompleteAsync(Guid tenantId, Guid uploadId, byte[] envelope, bool scanned, CancellationToken ct)
    {
        if (fault == UploadFault.AnswerLost) await inner.CompleteAsync(tenantId, uploadId, envelope, scanned, ct);
        throw new NpgsqlException("Synthetic connection failure.");
    }

    public Task<bool> ReleaseAsync(Guid tenantId, Guid uploadId, bool objectRemoved, CancellationToken ct) =>
        fault == UploadFault.DatabaseGone ? Task.FromException<bool>(new NpgsqlException("Synthetic connection failure."))
            : inner.ReleaseAsync(tenantId, uploadId, objectRemoved, ct);

    public Task<UploadReservation> ReserveAsync(ApiKeySendFence fence, string idempotencyKey, byte[] requestSha256,
        Guid uploadId, AttachmentDescriptor file, int lifetimeHours, CancellationToken ct) =>
        inner.ReserveAsync(fence, idempotencyKey, requestSha256, uploadId, file, lifetimeHours, ct);

    public Task RejectInfectedAsync(Guid tenantId, Guid uploadId, CancellationToken ct) =>
        inner.RejectInfectedAsync(tenantId, uploadId, ct);

    public Task<StagedUpload?> ReadAsync(Guid tenantId, Guid keyId, Guid uploadId, CancellationToken ct) =>
        inner.ReadAsync(tenantId, keyId, uploadId, ct);

    public Task<bool> DeleteAsync(Guid tenantId, Guid keyId, Guid uploadId, CancellationToken ct) =>
        inner.DeleteAsync(tenantId, keyId, uploadId, ct);
}

/// <summary>The public API of one organization over the delivery lab, with its restricted database roles, a private
/// folder as content store and a stand-in clamd.</summary>
internal sealed class AttachmentLab : IAsyncDisposable
{
    public const string UploadFunctions =
        "rystem_api_key_upload_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,uuid,text,text,bigint,text,bytea,integer), "
        + "rystem_api_key_upload_complete(uuid,uuid,bytea,text), rystem_api_key_upload_reject(uuid,uuid), "
        + "rystem_api_key_upload_release(uuid,uuid,boolean), rystem_api_key_upload_read(uuid,uuid,uuid), "
        + "rystem_api_key_upload_delete(uuid,uuid,uuid)";
    public const string RetentionFunctions =
        "rystem_content_retention_claim(integer), rystem_content_retention_confirm(uuid,uuid)";
    public const string Uploads = "/api/email/uploads";

    private readonly Recorder logs = new();
    private Dictionary<string, string> settings = [];
    private readonly List<WebApplicationFactory<Program>> hosts = [];

    public DeliveryLab Mail { get; private set; } = null!;
    public FakeClamd Clamd { get; } = new("stream: OK");
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "rystem-attach-" + Guid.NewGuid().ToString("N"));
    public byte[] ContentKey { get; } = RandomNumberGenerator.GetBytes(32);
    public string Secret { get; private set; } = "";
    public Guid KeyId { get; private set; }
    public HttpClient Client { get; private set; } = null!;
    public IReadOnlyCollection<string> Logs => logs.Lines;
    public IServiceProvider Services => hosts[0].Services;
    public IConfiguration Configuration => new ConfigurationBuilder()
        .AddInMemoryCollection(settings.ToDictionary(x => x.Key, x => (string?)x.Value)).Build();

    public static async Task<AttachmentLab> CreateAsync(string scopedConnection, string schema,
        params (string Key, string? Value)[] changes)
    {
        var lab = new AttachmentLab { Mail = await DeliveryLab.CreateAsync(scopedConnection, schema) };
        (lab.KeyId, lab.Secret) = await lab.IssueAsync("Files");
        var mail = lab.Mail;
        lab.settings = new()
        {
            ["ConnectionStrings:Postgres"] = scopedConnection,
            ["Administration:InitialPassword"] = "test-initial-secret-123456",
            ["Administration:AllowDevelopmentDefaults"] = "false",
            ["Administration:RequireMfa"] = "false",
            ["EmailPublicApi:Enabled"] = "true",
            ["EmailOutbox:RetentionEnabled"] = "false",
            ["EmailDns:RefreshEnabled"] = "false",
            ["EmailAttachments:Enabled"] = "true",
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = lab.Folder,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(lab.ContentKey),
            ["ContentScanner:Clamd:Host"] = "127.0.0.1",
            ["ContentScanner:Clamd:Port"] = lab.Clamd.Port.ToString(),
            ["ConnectionStrings:PostgresApiKeyIngress"] = await mail.RoleAsync("rystem_api_key_ingress_reserve(integer)"),
            ["ConnectionStrings:PostgresApiKeyAuthentication"] =
                await mail.RoleAsync("rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid)"),
            ["ConnectionStrings:PostgresApiKeySendAuthorization"] = await mail.RoleAsync(
                "rystem_api_key_send_snapshot(uuid,uuid,uuid), rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)"),
            ["ConnectionStrings:PostgresEmailOutbox"] = await mail.RoleAsync(DeliveryLab.EnqueueFunctions),
            ["ConnectionStrings:PostgresOutboxStatus"] = await mail.RoleAsync(
                "rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer)"),
            ["ConnectionStrings:PostgresEmailUpload"] = await mail.RoleAsync(UploadFunctions)
        };
        foreach (var (key, value) in changes)
            if (value is null) lab.settings.Remove(key);
            else lab.settings[key] = value;
        lab.Client = lab.Start();
        return lab;
    }

    /// <summary>A host on a real loopback port, for what the in-memory server does not have: connections.</summary>
    public int Listen(Action<IServiceCollection>? replaced = null)
    {
        var host = Factory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // The test talks plain HTTP on loopback; the TLS edge is not what is being measured.
            services.AddSingleton<IStartupFilter, HttpsSchemeFilter>();
            replaced?.Invoke(services);
        }));
        hosts.Add(host);
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.StartServer();
        return new Uri(host.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
    }

    /// <summary>Another host over the same database and folder, as after a restart or with other settings.</summary>
    public HttpClient Start(params (string Key, string Value)[] changes)
    {
        var host = Factory(changes);
        hosts.Add(host);
        return host.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    /// <summary>A host whose database fails when an upload is completed.</summary>
    public HttpClient Faulty(UploadFault fault) => With(services => services.AddSingleton<IUploadStore>(sp =>
        new FaultyUploads(sp.GetRequiredService<PostgresUploadStore>(), fault)));

    /// <summary>A host with some of its services replaced.</summary>
    public HttpClient With(Action<IServiceCollection> replaced)
    {
        var host = Factory().WithWebHostBuilder(builder => builder.ConfigureTestServices(replaced));
        hosts.Add(host);
        return host.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    private WebApplicationFactory<Program> Factory(params (string Key, string Value)[] changes)
    {
        var values = new Dictionary<string, string>(settings);
        foreach (var (key, value) in changes) values[key] = value;
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in values) builder.UseSetting(key, value);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(logs));
        });
    }

    public async Task<(Guid Id, string Secret)> IssueAsync(string name)
    {
        var issued = await Mail.Keys.IssueAsync(Mail.Actor, name, 30,
            [new("email.send", GrantTarget.Sender, Mail.SenderId)], CancellationToken.None);
        return (issued.Key!.Id, issued.Credential!.RevealOnce()!);
    }

    public static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>One upload request; a header set to null is left out.</summary>
    public HttpRequestMessage Upload(byte[] content, string name = "report.pdf", string type = "application/pdf",
        string idempotency = "upload-1", string? secret = null, HttpContent? body = null,
        params (string Header, string? Value)[] changes)
    {
        var headers = new Dictionary<string, string?>
        {
            ["Authorization"] = "Bearer " + (secret ?? Secret),
            ["Idempotency-Key"] = idempotency,
            ["Rystem-Sender-Id"] = Mail.SenderId.ToString(),
            ["Rystem-From"] = "sender@mail.test",
            ["Rystem-File-Name"] = Uri.EscapeDataString(name),
            ["Rystem-Content-SHA256"] = Sha256(content),
            ["Content-Type"] = type
        };
        foreach (var (header, value) in changes) headers[header] = value;
        var request = new HttpRequestMessage(HttpMethod.Post, Uploads) { Content = body ?? new ByteArrayContent(content) };
        foreach (var (header, value) in headers)
        {
            if (value is null) continue;
            if (header.StartsWith("Content-", StringComparison.Ordinal))
                request.Content.Headers.TryAddWithoutValidation(header, value);
            else request.Headers.TryAddWithoutValidation(header, value);
        }
        return request;
    }

    public async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> SendAsync(
        HttpRequestMessage request, HttpClient? client = null)
    {
        // The ingress allows 30 requests a minute from one address; these tests are not about that.
        await Mail.ExecuteAsync("DELETE FROM email_api_key_ingress_budget");
        using (request)
        {
            var response = await (client ?? Client).SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response);
        }
    }

    public async Task<Guid> ReadyAsync(byte[] content, string name = "report.pdf", string type = "application/pdf",
        string idempotency = "upload-1", string? secret = null)
    {
        var (status, body, _) = await SendAsync(Upload(content, name, type, idempotency, secret));
        Assert.True(status == HttpStatusCode.Created, $"{(int)status} {body}");
        return body.GetProperty("uploadId").GetGuid();
    }

    public HttpRequestMessage Request(HttpMethod method, string path, string? secret = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", secret ?? Secret);
        return request;
    }

    public string[] Objects() => Directory.Exists(Folder)
        ? Directory.GetFiles(Folder, "*", SearchOption.AllDirectories)
        : [];

    public Task<long> CountAsync(string where = "true") =>
        Mail.ScalarAsync<long>($"SELECT count(*) FROM email_uploads WHERE {where}");

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        foreach (var host in hosts) await host.DisposeAsync();
        await Clamd.DisposeAsync();
        // The pools of the roles this lab drops.
        NpgsqlConnection.ClearAllPools();
        await Mail.DisposeAsync();
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    private sealed class HttpsSchemeFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, inner) => { http.Request.Scheme = "https"; return inner(http); });
            next(app);
        };
    }

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}
