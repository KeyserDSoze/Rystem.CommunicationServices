using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Host tests share one database server and each migrates a schema of its own: one at a time.</summary>
[CollectionDefinition(Name)]
public sealed class HostCollection
{
    public const string Name = "Service host";
}

/// <summary>The real service over PostgreSQL with its restricted database roles, one organization with a sender, an
/// API key and a published template, a private folder as content store and a stand-in virus scanner.</summary>
internal sealed class ServiceLab : IAsyncDisposable
{
    public const string From = "sender@mail.test";
    public const string TemplateText = "Hello {{name}}{{#if note}}{{note}}{{note}}{{note}}{{note}}{{note}}{{/if}}";

    private readonly string schema = "sdk_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly List<string> roles = [];
    private readonly List<WebApplicationFactory<Program>> hosts = [];
    private readonly Dictionary<string, string?> settings = [];
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "rystem-sdk-" + Guid.NewGuid().ToString("N"));
    public FakeClamd Clamd { get; } = new("stream: OK");
    public WebApplicationFactory<Program> Host { get; private set; } = null!;
    public Guid TenantId { get; } = Guid.NewGuid();
    public MembershipActor Actor { get; private set; } = null!;
    public Guid SenderId { get; private set; }
    public Guid KeyId { get; private set; }
    public string ApiKey { get; private set; } = "";
    public Guid TemplateId { get; private set; }

    private string ScopedConnection => new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;

    public static async Task<ServiceLab> CreateAsync()
    {
        var lab = new ServiceLab();
        await lab.InitializeAsync();
        return lab;
    }

    private async Task InitializeAsync()
    {
        await ExecuteAsync($"CREATE SCHEMA {schema}", connection);
        Dictionary<string, string?> common = new()
        {
            ["ConnectionStrings:Postgres"] = ScopedConnection,
            ["Administration:InitialPassword"] = "test-initial-secret-123456",
            ["Administration:AllowDevelopmentDefaults"] = "false",
            ["Administration:RequireMfa"] = "false"
        };
        // The first host migrates and bootstraps without the public API.
        var admin = Factory(common);
        hosts.Add(admin);
        _ = admin.Services;
        var administrator = Guid.NewGuid();
        var domain = Guid.NewGuid();
        Actor = new(TenantId, administrator, 0);
        await ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{TenantId}','Synthetic SDK');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{TenantId}',1);
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{TenantId}','{administrator}','sdk','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{TenantId}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        var policy = admin.Services.GetRequiredService<DomainAdmissionPolicy>();
        var scoped = admin.Services.GetRequiredService<TenantDatabase>();
        SenderId = (await new PostgresSenderStore(scoped, policy).CreateAsync(Actor, domain, From, CancellationToken.None)).Sender!.Identity.Id;
        var issued = await new PostgresApiKeyStore(scoped, policy).IssueAsync(Actor, "SDK", 30,
            [new("email.send", GrantTarget.Sender, SenderId)], CancellationToken.None);
        KeyId = issued.Key!.Id;
        ApiKey = issued.Credential!.RevealOnce()!;
        TemplateId = await PublishAsync(admin.Services, "SDK", "Order {{order}}", TemplateText);

        var enqueue = await RoleAsync("rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[])");
        await ExecuteAsync($"""
            DO $$
            DECLARE item regprocedure;
            BEGIN
                FOR item IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox_template_%'
                LOOP
                    EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO {new NpgsqlConnectionStringBuilder(enqueue).Username}', item);
                END LOOP;
            END $$
            """);
        foreach (var (key, value) in common) settings[key] = value;
        foreach (var (key, value) in new Dictionary<string, string?>
        {
            ["EmailPublicApi:Enabled"] = "true",
            ["EmailTemplates:Enabled"] = "true",
            ["EmailOutbox:RetentionEnabled"] = "false",
            ["EmailDns:RefreshEnabled"] = "false",
            ["EmailAttachments:Enabled"] = "true",
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = Folder,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(new byte[32]),
            ["ContentScanner:Clamd:Host"] = "127.0.0.1",
            ["ContentScanner:Clamd:Port"] = Clamd.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ConnectionStrings:PostgresApiKeyIngress"] = await RoleAsync("rystem_api_key_ingress_reserve(integer)"),
            ["ConnectionStrings:PostgresApiKeyAuthentication"] =
                await RoleAsync("rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid)"),
            ["ConnectionStrings:PostgresApiKeySendAuthorization"] = await RoleAsync(
                "rystem_api_key_send_snapshot(uuid,uuid,uuid), rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)"),
            ["ConnectionStrings:PostgresEmailOutbox"] = enqueue,
            ["ConnectionStrings:PostgresOutboxStatus"] = await RoleAsync(
                "rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer)"),
            ["ConnectionStrings:PostgresEmailUpload"] = await RoleAsync(
                "rystem_api_key_upload_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,uuid,text,text,bigint,text,bytea,integer), "
                + "rystem_api_key_upload_complete(uuid,uuid,bytea,text), rystem_api_key_upload_reject(uuid,uuid), "
                + "rystem_api_key_upload_release(uuid,uuid,boolean), rystem_api_key_upload_read(uuid,uuid,uuid), "
                + "rystem_api_key_upload_delete(uuid,uuid,uuid)")
        }) settings[key] = value;
        Host = Start();
    }

    /// <returns>Another sender of the organization on a domain of its own, and an API key that may send with it.</returns>
    public async Task<(Guid SenderId, string ApiKey)> AddSenderAsync(string asciiDomain, string address)
    {
        var domain = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{TenantId}','{domain}','{asciiDomain}',repeat('y',84),true,clock_timestamp()+interval '1 hour')
            """);
        var policy = Host.Services.GetRequiredService<DomainAdmissionPolicy>();
        var scoped = Host.Services.GetRequiredService<TenantDatabase>();
        var sender = (await new PostgresSenderStore(scoped, policy).CreateAsync(Actor, domain, address, CancellationToken.None))
            .Sender!.Identity.Id;
        var issued = await new PostgresApiKeyStore(scoped, policy).IssueAsync(Actor, asciiDomain, 30,
            [new("email.send", GrantTarget.Sender, sender)], CancellationToken.None);
        return (sender, issued.Credential!.RevealOnce()!);
    }

    /// <returns>The ID of a new template with one published version.</returns>
    public Task<Guid> PublishAsync(string name, string subject, string text) => PublishAsync(Host.Services, name, subject, text);

    private async Task<Guid> PublishAsync(IServiceProvider services, string name, string subject, string text)
    {
        var templates = services.GetRequiredService<TemplateService>();
        var id = (await templates.CreateAsync(Actor, name, CancellationToken.None)).Template!.Summary.Id;
        var draft = (await templates.CreateDraftAsync(Actor, id, 0, null, CancellationToken.None)).Template!;
        var saved = await templates.SaveDraftAsync(Actor, id, draft.Versions[0].Revision, new(subject, null, text), null,
            CancellationToken.None);
        await templates.PublishAsync(Actor, id, saved.Version!.Version.Revision, CancellationToken.None);
        return id;
    }

    /// <summary>A host of the public API over the same database, with changed settings.</summary>
    public WebApplicationFactory<Program> Start(Action<IWebHostBuilder>? configure = null, params (string Key, string? Value)[] changes)
    {
        var values = new Dictionary<string, string?>(settings);
        foreach (var (key, value) in changes) values[key] = value;
        var host = Factory(values);
        if (configure is not null) hosts.Add(host = host.WithWebHostBuilder(configure));
        else hosts.Add(host);
        return host;
    }

    private static WebApplicationFactory<Program> Factory(Dictionary<string, string?> values) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(values));
        });

    /// <summary>A client of this organization over a host. Each request starts with a fresh request window, so that the
    /// limits of one address are only met where a test sets them.</summary>
    public RystemEmailClient Client(Action<RystemClientOptions>? configure = null, WebApplicationFactory<Program>? host = null,
        bool freshWindow = true, params DelegatingHandler[] handlers)
    {
        var options = new RystemClientOptions
        {
            BaseAddress = new Uri("https://localhost/"), ApiKey = ApiKey, MaxAttempts = 1
        };
        configure?.Invoke(options);
        HttpMessageHandler chain = (host ?? Host).Server.CreateHandler();
        if (freshWindow) chain = new FreshWindow(this) { InnerHandler = chain };
        foreach (var handler in handlers.Reverse())
        {
            handler.InnerHandler = chain;
            chain = handler;
        }
        return new RystemEmailClient(chain, options);
    }

    /// <summary>Over a handler of a test's own: each request starts with a fresh request window.</summary>
    public DelegatingHandler FreshWindows(HttpMessageHandler inner) => new FreshWindow(this) { InnerHandler = inner };

    public EmailMessage Message(string? idempotencyKey = null) => new()
    {
        SenderId = SenderId, From = From, To = ["first@example.org"], Subject = "Synthetic subject",
        TextBody = "Synthetic body", IdempotencyKey = idempotencyKey
    };

    public Task ResetLimitsAsync() => ExecuteAsync(
        "DELETE FROM email_api_key_ingress_budget; DELETE FROM email_send_key_budget; DELETE FROM email_send_tenant_budget;");

    public Task ExecuteAsync(string sql) => ExecuteAsync(sql, ScopedConnection);

    private static async Task ExecuteAsync(string sql, string target)
    {
        await using var db = new NpgsqlConnection(target);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull or null ? default! : (T)value;
    }

    private async Task<string> RoleAsync(string functions)
    {
        var role = "sdk_" + Guid.NewGuid().ToString("N");
        roles.Add(role);
        await ExecuteAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT EXECUTE ON FUNCTION {functions} TO {role};
            """);
        return new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in Enumerable.Reverse(hosts)) await host.DisposeAsync();
        await Clamd.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
        foreach (var role in roles) await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE IF EXISTS {role}", connection);
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    private sealed class FreshWindow(ServiceLab lab) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await lab.ResetLimitsAsync();
            return await base.SendAsync(request, ct);
        }
    }
}
