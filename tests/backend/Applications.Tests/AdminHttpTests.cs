using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Tests;

// The DKIM signing slot is process-wide: classes that sign must not run in parallel.
[Collection("DKIM signing")]
public sealed class AdminHttpTests : PostgresHostFixture
{
    [Fact]
    public async Task Readiness_is_distinct_from_liveness_and_checks_supported_database_schema()
    {
        using var client=Client();
        using(var response=await client.GetAsync("/api/ready"))
        {
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore==true);
            Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ready").GetBoolean());
        }
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using(var command=new NpgsqlCommand("CREATE OR REPLACE FUNCTION rystem_schema_version() RETURNS integer LANGUAGE sql SECURITY DEFINER AS 'SELECT 0'",db))
            await command.ExecuteNonQueryAsync();
        using(var response=await client.GetAsync("/api/ready"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable,response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore==true);
            var body=await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.GetProperty("ready").GetBoolean());
            Assert.Single(body.EnumerateObject());
        }
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health")).StatusCode);
        await using var healthOnly=MakeFactory(null).WithWebHostBuilder(builder=>
            builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["Administration:Enabled"]="false",
                ["ConnectionStrings:Postgres"]=""
            })));
        using var probe=Client(healthOnly);
        Assert.Equal(HttpStatusCode.OK,(await probe.GetAsync("/api/health")).StatusCode);
        using var notReady=await probe.GetAsync("/api/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable,notReady.StatusCode);
        Assert.True(notReady.Headers.CacheControl?.NoStore==true);
        Assert.False((await notReady.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ready").GetBoolean());
    }

    [Fact]
    public async Task Bootstrap_login_forced_change_and_old_sessions_revoked()
    {
        using var first = Client();
        using var second = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/admin/profile")).StatusCode);
        using var login = await Login(first, Initial);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookies = login.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Contains(cookies, value => value.StartsWith("__Host-rystem-session=", StringComparison.Ordinal) &&
            value.Contains("secure", StringComparison.OrdinalIgnoreCase) && value.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
            value.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
        var state = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(state.GetProperty("mustChangePassword").GetBoolean());
        Assert.False(state.TryGetProperty("passwordHash", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await first.GetAsync("/api/admin/profile")).StatusCode);
        using var login2 = await Login(second, Initial);
        Assert.Equal(HttpStatusCode.OK, login2.StatusCode);

        using var change = await Post(first, "password", new { oldPassword = Initial, newPassword = Replacement }, await Csrf(first));
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(first, Initial)).StatusCode);
        using var renewed = await Login(first, Replacement);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/admin/profile")).StatusCode);
    }

    [Fact]
    public async Task Unsafe_requests_require_csrf_and_logout_revokes_replayed_cookie()
    {
        using var client = Client();
        using var denied = await Post(client, "login", new { username = "admin", password = Initial }, null);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var loggedIn = await Login(client, Initial);
        Assert.Equal(HttpStatusCode.OK, loggedIn.StatusCode);
        var cookie = loggedIn.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("__Host-rystem-session=", StringComparison.Ordinal)).Split(';')[0];
        using var noCsrf = await Post(client, "logout", new { }, null);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using var logout = await Post(client, "logout", new { }, await Csrf(client));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var replay = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        replay.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await replay.GetAsync("/api/admin/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Login_throttle_is_persistent_across_hosts()
    {
        using var client = Client();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(client, "incorrect")).StatusCode);
        await using var other = MakeFactory(null);
        using var otherClient = Client(other);
        using var response = await Login(otherClient, Initial);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task Production_refuses_insecure_transport_and_missing_bootstrap_secret()
    {
        await using var missing = MakeFactory(null);
        Assert.ThrowsAny<Exception>(() => missing.CreateClient());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/admin/auth/csrf")).StatusCode);
    }

    [Fact]
    public async Task Expired_session_is_rejected_and_restart_preserves_password()
    {
        using var client = Client();
        using var login = await Login(client, Initial);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await using (var db = new NpgsqlConnection(ScopedConnection))
        {
            await db.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE admin_sessions SET expires_at = now() - interval '1 second'", db);
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/auth/me")).StatusCode);
        await using var other = MakeFactory(null);
        using var restarted = Client(other);
        Assert.Equal(HttpStatusCode.OK, (await Login(restarted, Initial)).StatusCode);
    }

    [Fact]
    public async Task Outbox_retention_startup_is_opt_in_and_requires_distinct_role()
    {
        // Existing default factory deliberately has no retention connection.
        using var disabled=Client();
        Assert.Equal(HttpStatusCode.OK,(await disabled.GetAsync("/api/health")).StatusCode);
        await using var missing=MakeFactory(null).WithWebHostBuilder(builder=>
            builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["EmailOutbox:RetentionEnabled"]="true",
                ["ConnectionStrings:PostgresOutboxRetention"]=""
            })));
        Assert.ThrowsAny<Exception>(()=>missing.CreateClient());
        await using var owner=MakeFactory(null).WithWebHostBuilder(builder=>
            builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["EmailOutbox:RetentionEnabled"]="true",
                ["ConnectionStrings:PostgresOutboxRetention"]=ScopedConnection
            })));
        Assert.ThrowsAny<Exception>(()=>owner.CreateClient());
        await using var healthOnly=MakeFactory(null).WithWebHostBuilder(builder=>
            builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["Administration:Enabled"]="false",
                ["EmailOutbox:RetentionEnabled"]="true"
            })));
        Assert.ThrowsAny<Exception>(()=>healthOnly.CreateClient());
    }

    [Fact]
    public async Task Outbox_retention_host_starts_with_dedicated_execute_only_role()
    {
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        var role="retentionhost_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using (var setup=new NpgsqlCommand($"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_retention() TO {role};
            """,db))
            await setup.ExecuteNonQueryAsync();
        try
        {
            var restricted=new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            await using var host=MakeFactory(null).WithWebHostBuilder(builder=>
                builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(new Dictionary<string,string?>
                {
                    ["EmailOutbox:RetentionEnabled"]="true",
                    ["ConnectionStrings:PostgresOutboxRetention"]=restricted
                })));
            using var client=Client(host);
            Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health")).StatusCode);
            var hosted=host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
                .OfType<Rystem.CommunicationServices.Applications.Email.OutboxRetentionHostedService>();
            Assert.Single(hosted);
        }
        finally
        {
            await using var cleanup=new NpgsqlCommand($"DROP OWNED BY {role}; DROP ROLE {role}",db);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Hosted_dispatch_is_opt_in_and_requires_validated_separate_roles()
    {
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        var worker="dispatchworker_"+Guid.NewGuid().ToString("N");
        var signer="dispatchsigner_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using (var setup=new NpgsqlCommand($"""
            CREATE ROLE {worker} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            CREATE ROLE {signer} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {worker},{signer};
            GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {worker};
            GRANT EXECUTE ON FUNCTION rystem_dkim_signing_snapshot(uuid,uuid),
                rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint) TO {signer};
            """,db))
            await setup.ExecuteNonQueryAsync();
        try
        {
            var workerConnection=new NpgsqlConnectionStringBuilder(ScopedConnection){Username=worker,Password=password}.ConnectionString;
            var signingConnection=new NpgsqlConnectionStringBuilder(ScopedConnection){Username=signer,Password=password}.ConnectionString;
            var settings=new Dictionary<string,string?>
            {
                ["EmailOutbox:DispatchEnabled"]="true",
                ["EmailDkim:Enabled"]="true",
                ["EmailDkim:WrappingKeyId"]="synthetic",
                ["EmailDkim:WrappingKeyBase64"]=Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                ["EmailSmtp:Host"]="127.0.0.1",
                ["EmailSmtp:Port"]="1",
                ["EmailSmtp:Tls"]="StartTls",
                ["ConnectionStrings:PostgresOutboxWorker"]=workerConnection,
                ["ConnectionStrings:PostgresDkimSigning"]=signingConnection
            };
            WebApplicationFactory<Program> Host(Dictionary<string,string?> overrides)
            {
                var values=new Dictionary<string,string?>(settings);
                foreach(var pair in overrides) values[pair.Key]=pair.Value;
                return MakeFactory(null).WithWebHostBuilder(builder=>
                    builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(values)));
            }
            foreach(var overrides in new Dictionary<string,string?>[]
            {
                new() {["EmailDkim:Enabled"]="false"},
                new() {["Administration:Enabled"]="false"},
                new() {["EmailSmtp:Tls"]="Auto"},
                new() {["ConnectionStrings:PostgresOutboxWorker"]=ScopedConnection},
                new() {["ConnectionStrings:PostgresDkimSigning"]=workerConnection},
                new() {["ConnectionStrings:PostgresDkimSigning"]=""}
            })
            {
                await using var invalid=Host(overrides);
                Assert.ThrowsAny<Exception>(()=>invalid.CreateClient());
            }
            // Empty schema outbox: no SMTP socket is opened. Verify startup/stop with real restricted roles.
            await using(var host=Host(new()))
            {
                using var client=Client(host);
                Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health")).StatusCode);
                Assert.Single(host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
                    .OfType<Rystem.CommunicationServices.Applications.Email.OutboxDispatchHostedService>());
            }
        }
        finally
        {
            await using var cleanup=new NpgsqlCommand($"DROP OWNED BY {worker},{signer}; DROP ROLE {worker},{signer}",db);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Public_email_api_requires_restricted_roles_and_enforces_fenced_idempotent_submission()
    {
        const string route="/api/email/messages";
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.NotFound,(await initialized.GetAsync(route+"/"+Guid.NewGuid())).StatusCode);
        var tenant=Guid.NewGuid();
        var admin=Guid.NewGuid();
        var domain=Guid.NewGuid();
        var foreignTenant=Guid.NewGuid();
        var foreignAdmin=Guid.NewGuid();
        var foreignDomain=Guid.NewGuid();
        var roles=new[]{"ingress_","keyauth_","sendauth_","enqueue_","status_"}.Select(prefix=>prefix+Guid.NewGuid().ToString("N")).ToArray();
        var password=Guid.NewGuid().ToString("N");
        var (ingress,auth,sendauth,enqueue,status)=(roles[0],roles[1],roles[2],roles[3],roles[4]);
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            await cmd.ExecuteNonQueryAsync();
        }
        try
        {
            foreach(var role in roles)
                await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            await Execute($"""
                GRANT EXECUTE ON FUNCTION rystem_api_key_ingress_reserve(integer) TO {ingress};
                GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {auth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_send_snapshot(uuid,uuid,uuid),
                    rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {sendauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {status};
                INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic public API'),('{foreignTenant}','Synthetic foreign tenant');
                INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1),('{foreignTenant}',1);
                INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                    VALUES ('{tenant}','{admin}','publiclab','unused',false,0),
                           ('{foreignTenant}','{foreignAdmin}','foreignlab','unused',false,0);
                INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                    VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour'),
                           ('{foreignTenant}','{foreignDomain}','other.test',repeat('y',84),true,clock_timestamp()+interval '1 hour');
                """);
            var scoped=factory.Services.GetRequiredService<TenantDatabase>();
            var policy=factory.Services.GetRequiredService<DomainAdmissionPolicy>();
            var actor=new MembershipActor(tenant,admin,0);
            var foreignActor=new MembershipActor(foreignTenant,foreignAdmin,0);
            var senders=new PostgresSenderStore(scoped,policy);
            var sender=(await senders.CreateAsync(actor,domain,"sender@mail.test",CancellationToken.None)).Sender!.Identity.Id;
            var foreignSender=(await senders.CreateAsync(foreignActor,foreignDomain,"sender@other.test",CancellationToken.None)).Sender!.Identity.Id;
            var keys=new PostgresApiKeyStore(scoped,policy);
            var active=await keys.IssueAsync(actor,"Active public API",30,[new("email.send",GrantTarget.Sender,sender)],CancellationToken.None);
            var other=await keys.IssueAsync(actor,"Other public key",30,[new("email.send",GrantTarget.Sender,sender)],CancellationToken.None);
            var foreign=await keys.IssueAsync(foreignActor,"Foreign public API",30,[new("email.send",GrantTarget.Sender,foreignSender)],CancellationToken.None);
            Assert.Equal(DomainStatus.Success,active.Status);
            Assert.Equal(DomainStatus.Success,other.Status);
            Assert.Equal(DomainStatus.Success,foreign.Status);
            var secret=active.Credential!.RevealOnce()!;
            var otherSecret=other.Credential!.RevealOnce()!;
            var foreignSecret=foreign.Credential!.RevealOnce()!;
            var suppressions=new PostgresRecipientSuppressionStore(scoped);
            Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(actor,"blocked@lab.test",CancellationToken.None));

            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            var settings=new Dictionary<string,string?>
            {
                ["EmailPublicApi:Enabled"]="true",
                ["EmailOutbox:RetentionEnabled"]="false",
                ["EmailDns:RefreshEnabled"]="false",
                ["ConnectionStrings:PostgresApiKeyIngress"]=ConnectionFor(ingress),
                ["ConnectionStrings:PostgresApiKeyAuthentication"]=ConnectionFor(auth),
                ["ConnectionStrings:PostgresApiKeySendAuthorization"]=ConnectionFor(sendauth),
                ["ConnectionStrings:PostgresEmailOutbox"]=ConnectionFor(enqueue),
                ["ConnectionStrings:PostgresOutboxStatus"]=ConnectionFor(status)
            };
            WebApplicationFactory<Program> Host(Dictionary<string,string?> overrides)
            {
                var values=new Dictionary<string,string?>(settings);
                foreach(var pair in overrides) values[pair.Key]=pair.Value;
                return MakeFactory(null).WithWebHostBuilder(builder=>
                    builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(values)));
            }
            // The same host without worker flags runs retention and DNS refresh, or names what is missing.
            foreach(var (flag,setting) in new[]{
                ("EmailDns:RefreshEnabled","ConnectionStrings:PostgresDnsWorker"),
                ("EmailOutbox:RetentionEnabled","ConnectionStrings:PostgresOutboxRetention")})
            {
                await using var unflagged=Host(new(){[flag]=null});
                Assert.Contains(setting,Assert.ThrowsAny<Exception>(()=>unflagged.CreateClient()).ToString());
            }
            foreach(var overrides in new Dictionary<string,string?>[]
            {
                new(){["ConnectionStrings:PostgresApiKeyIngress"]=""},
                new(){["ConnectionStrings:PostgresApiKeyAuthentication"]=ScopedConnection},
                new(){["ConnectionStrings:PostgresEmailOutbox"]=ConnectionFor(status)},
                new(){["Administration:Enabled"]="false"}
            })
            {
                await using var invalid=Host(overrides);
                Assert.ThrowsAny<Exception>(()=>invalid.CreateClient());
            }
            await using(var host=Host(new()))
            {
                using var client=Client(host);
                using var insecure=host.CreateClient(new WebApplicationFactoryClientOptions
                {BaseAddress=new Uri("http://localhost"),AllowAutoRedirect=false});
                insecure.DefaultRequestHeaders.Add("X-Forwarded-Proto","https");
                object Payload(Guid? selected=null,string recipient="first@lab.test",string? text="Synthetic body",string? html=null)=>
                    new {senderId=selected??sender,from="sender@mail.test",recipients=new[]{recipient},subject="Synthetic subject",textBody=text,htmlBody=html};
                async Task<HttpResponseMessage> Submit(HttpClient target,string? credential,HttpContent content,string? idempotency="synthetic-key")
                {
                    using var request=new HttpRequestMessage(HttpMethod.Post,route){Content=content};
                    if(credential is not null) request.Headers.Authorization=new("Bearer",credential);
                    if(idempotency is not null) request.Headers.Add("Idempotency-Key",idempotency);
                    return await target.SendAsync(request);
                }
                async Task<HttpResponseMessage> Read(Guid id,string? credential)
                {
                    using var request=new HttpRequestMessage(HttpMethod.Get,route+"/"+id.ToString("D"));
                    if(credential is not null) request.Headers.Authorization=new("Bearer",credential);
                    return await client.SendAsync(request);
                }
                using(var response=await Submit(insecure,secret,JsonContent.Create(Payload())))
                    Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
                using(var response=await Submit(client,null,new StringContent("{invalid",System.Text.Encoding.UTF8,"application/json")))
                {
                    Assert.Equal(HttpStatusCode.Unauthorized,response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore==true);
                }
                using(var response=await Submit(client,secret,JsonContent.Create(Payload()),null))
                    Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
                using(var response=await Submit(client,secret,new StringContent("not json")))
                    Assert.Equal(HttpStatusCode.UnsupportedMediaType,response.StatusCode);
                using(var response=await Submit(client,secret,new StringContent(new string('x',65537),System.Text.Encoding.UTF8,"application/json")))
                    Assert.Equal(HttpStatusCode.RequestEntityTooLarge,response.StatusCode);
                var raw=JsonSerializer.Serialize(Payload());
                foreach(var invalid in new[]{raw[..^1]+",\"tenantId\":\"ignored\"}",raw[..^1]+",\"subject\":\"duplicate\"}","{"})
                {
                    using var response=await Submit(client,secret,new StringContent(invalid,System.Text.Encoding.UTF8,"application/json"));
                    Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
                }
                using(var invalidUtf8=new ByteArrayContent([0x7b,0x22,0xff,0x22,0x7d]))
                {
                    invalidUtf8.Headers.ContentType=new("application/json");
                    using var response=await Submit(client,secret,invalidUtf8);
                    Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
                }
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(selected:Guid.NewGuid()))))
                    Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
                using(var response=await Submit(client,foreignSecret,JsonContent.Create(Payload())))
                    Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(text:null,html:"<p>Bad\u0000HTML</p>"))))
                    Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(recipient:"blocked@lab.test")),"suppressed-key"))
                    Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
                Guid message;
                using(var response=await Submit(client,secret,JsonContent.Create(Payload())))
                {
                    Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore==true);
                    var body=await response.Content.ReadFromJsonAsync<JsonElement>();
                    message=body.GetProperty("messageId").GetGuid();
                    Assert.False(body.GetProperty("duplicate").GetBoolean());
                    Assert.Equal(route+"/"+message.ToString("D"),response.Headers.Location?.OriginalString);
                }
                using(var response=await Submit(client,secret,JsonContent.Create(Payload())))
                {
                    Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
                    var body=await response.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal(message,body.GetProperty("messageId").GetGuid());
                    Assert.True(body.GetProperty("duplicate").GetBoolean());
                }
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(text:"Changed"))))
                    Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
                Guid htmlMessage;
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(text:null,html:"<p>HTML body</p>")),"html-key"))
                {
                    Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
                    var body=await response.Content.ReadFromJsonAsync<JsonElement>();
                    htmlMessage=body.GetProperty("messageId").GetGuid();
                    Assert.False(body.GetProperty("duplicate").GetBoolean());
                }
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(text:null,html:"<p>HTML body</p>")),"html-key"))
                {
                    Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
                    var body=await response.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal(htmlMessage,body.GetProperty("messageId").GetGuid());
                    Assert.True(body.GetProperty("duplicate").GetBoolean());
                }
                using(var response=await Submit(client,secret,JsonContent.Create(Payload(text:null,html:"<p>Changed HTML</p>")),"html-key"))
                    Assert.Equal(HttpStatusCode.Conflict,response.StatusCode);
                using(var response=await Read(message,secret))
                {
                    Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore==true);
                    var body=await response.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("pending",body.GetProperty("state").GetString());
                    Assert.Equal(message,body.GetProperty("messageId").GetGuid());
                    Assert.Equal(0,body.GetProperty("attemptCount").GetInt32());
                    Assert.Equal(new[]{"attemptCount","completedAt","createdAt","failure","hardBounces","messageId","recipients","state","temporaryBounces","transport"},
                        body.EnumerateObject().Select(x=>x.Name).OrderBy(x=>x,StringComparer.Ordinal).ToArray());
                }
                using(var response=await Read(htmlMessage,secret))
                {
                    Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                    var body=await response.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("pending",body.GetProperty("state").GetString());
                }
                foreach(var credential in new[]{otherSecret,foreignSecret})
                {
                    using var response=await Read(message,credential);
                    Assert.Equal(HttpStatusCode.NotFound,response.StatusCode);
                }
                using(var response=await Read(message,null))
                    Assert.Equal(HttpStatusCode.Unauthorized,response.StatusCode);
                using(var response=await Read(Guid.NewGuid(),secret))
                    Assert.Equal(HttpStatusCode.NotFound,response.StatusCode);
                Assert.Equal(DomainStatus.Success,await keys.RevokeAsync(actor,active.Key!.Id,CancellationToken.None));
                using(var response=await Read(message,secret))
                    Assert.Equal(HttpStatusCode.Unauthorized,response.StatusCode);
                // Synthetic budget saturation, no dependence on timing or request count.
                await Execute("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
                using(var response=await Read(message,otherSecret))
                {
                    Assert.Equal(HttpStatusCode.TooManyRequests,response.StatusCode);
                    Assert.Equal("60",response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                await using var count=new NpgsqlCommand("SELECT count(*) FROM email_outbox",db);
                Assert.Equal(2L,(long)(await count.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            foreach(var role in roles)
                await Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    private static object AddressedPayload(Guid sender,object? recipients=null,object? cc=null,object? bcc=null,object? replyTo=null)=>
        new {senderId=sender,from="sender@mail.test",recipients=recipients??new[]{"first@example.org","second@example.net"},
            cc,bcc,replyTo,subject="Synthetic SMTP acceptance",textBody="Synthetic body",htmlBody="<p>Synthetic body</p>"};

    private static async Task<(HttpStatusCode Status,JsonElement Body)> SubmitAddressed(HttpClient client,string secret,
        string idempotency,string json)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"/api/email/messages")
            {Content=new StringContent(json,System.Text.Encoding.UTF8,"application/json")};
        request.Headers.Authorization=new("Bearer",secret);
        request.Headers.Add("Idempotency-Key",idempotency);
        using var response=await client.SendAsync(request);
        var text=await response.Content.ReadAsStringAsync();
        return (response.StatusCode,text.Length==0?default:JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Hosted_address_roles_are_parsed_suppressed_delivered_bounced_and_purged()
    {
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        var tenant=Guid.NewGuid();
        var admin=Guid.NewGuid();
        var domain=Guid.NewGuid();
        var identity=new DkimKeyIdentity(tenant,domain,Guid.NewGuid(),"mail.test");
        var wrapping=RandomNumberGenerator.GetBytes(32);
        using var protector=new DkimKeyProtector("synthetic",wrapping);
        var protectedKey=protector.Generate(identity);
        var roles=new[]{"worker_","signer_","enqueue_","sendauth_","ingress_","keyauth_","status_"}.Select(prefix=>prefix+Guid.NewGuid().ToString("N")).ToArray();
        var password=Guid.NewGuid().ToString("N");
        var (worker,signer,enqueue,sendauth,ingress,keyauth,status)=(roles[0],roles[1],roles[2],roles[3],roles[4],roles[5],roles[6]);
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            return await cmd.ExecuteScalarAsync();
        }
        try
        {
            foreach(var role in roles)
                await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            await Execute($"""
                GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {worker};
                GRANT EXECUTE ON FUNCTION rystem_dkim_signing_snapshot(uuid,uuid),
                    rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint) TO {signer};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue};
                GRANT EXECUTE ON FUNCTION rystem_api_key_send_snapshot(uuid,uuid,uuid),
                    rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {sendauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_ingress_reserve(integer) TO {ingress};
                GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {keyauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {status};
                INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic address roles');
                INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                    VALUES ('{tenant}','{admin}','roleslab','unused',false,0);
                INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                    VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
                """);
            await using(var keyCommand=new NpgsqlCommand("""
                INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                    publication_version,publication_verified_until,publication_domain_version)
                VALUES (@tenant,@domain,@key,@public,@wrapping,@envelope,'active',0,clock_timestamp()+interval '1 hour',0)
                """,db))
            {
                keyCommand.Parameters.AddWithValue("tenant",tenant);
                keyCommand.Parameters.AddWithValue("domain",domain);
                keyCommand.Parameters.AddWithValue("key",identity.KeyId);
                keyCommand.Parameters.AddWithValue("public",protectedKey.PublicKey.PublicKey);
                keyCommand.Parameters.AddWithValue("wrapping",protectedKey.WrappingKeyId);
                keyCommand.Parameters.AddWithValue("envelope",protectedKey.Envelope);
                await keyCommand.ExecuteNonQueryAsync();
            }
            var actor=new MembershipActor(tenant,admin,0);
            var policy=factory.Services.GetRequiredService<DomainAdmissionPolicy>();
            var scoped=factory.Services.GetRequiredService<TenantDatabase>();
            const string acceptedName="Ufficio Fatturazione \u2013 Citt\u00e0, S.p.A.";
            var senders=new PostgresSenderStore(scoped,policy);
            var sender=(await senders.CreateAsync(actor,domain,"sender@mail.test",acceptedName,CancellationToken.None)).Sender!.Identity.Id;
            var issued=await new PostgresApiKeyStore(scoped,policy).IssueAsync(actor,"Roles",30,[new("email.send",GrantTarget.Sender,sender)],CancellationToken.None);
            var secret=issued.Credential!.RevealOnce()!;
            var suppressions=new PostgresRecipientSuppressionStore(scoped);
            Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(actor,"blocked@example.org",CancellationToken.None));
            using var listener=new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            // With the trusted lab certificate the lab relay captures the wire; otherwise a scripted relay
            // whose authority only this host trusts.
            var certificatePath=Environment.GetEnvironmentVariable("SMTP_TLS_PFX");
            await using var fake=certificatePath is null?new Mail.FakeSmtpPeer():null;
            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            var publicSettings=new Dictionary<string,string?>
            {
                ["EmailPublicApi:Enabled"]="true",
                ["EmailOutbox:RetentionEnabled"]="false",
                ["EmailDns:RefreshEnabled"]="false",
                ["ConnectionStrings:PostgresApiKeyIngress"]=ConnectionFor(ingress),
                ["ConnectionStrings:PostgresApiKeyAuthentication"]=ConnectionFor(keyauth),
                ["ConnectionStrings:PostgresApiKeySendAuthorization"]=ConnectionFor(sendauth),
                ["ConnectionStrings:PostgresEmailOutbox"]=ConnectionFor(enqueue),
                ["ConnectionStrings:PostgresOutboxStatus"]=ConnectionFor(status)
            };
            var dispatchSettings=new Dictionary<string,string?>(publicSettings)
            {
                ["EmailOutbox:DispatchEnabled"]="true",["EmailDkim:Enabled"]="true",
                ["EmailDkim:WrappingKeyId"]="synthetic",["EmailDkim:WrappingKeyBase64"]=Convert.ToBase64String(wrapping),
                ["EmailSmtp:Host"]="127.0.0.1",["EmailSmtp:Port"]=(fake?.Port??((IPEndPoint)listener.LocalEndpoint).Port).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["EmailSmtp:Tls"]="StartTls",
                ["ConnectionStrings:PostgresOutboxWorker"]=ConnectionFor(worker),
                ["ConnectionStrings:PostgresDkimSigning"]=ConnectionFor(signer)
            };
            WebApplicationFactory<Program> Host(Dictionary<string,string?> values)=>MakeFactory(null).WithWebHostBuilder(builder=>
                builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(values)));

            string[] copy=["copy@example.org"],hidden=["hidden@example.net","secret@example.org"],replies=["replies@example.net"];
            var full=JsonSerializer.Serialize(AddressedPayload(sender,cc:copy,bcc:hidden,replyTo:replies));
            Guid good,ccBlocked,bccBlocked;
            await using(var host=Host(publicSettings))
            {
                using var client=Client(host);
                async Task<HttpStatusCode> Status(string key,object payload)=>
                    (await SubmitAddressed(client,secret,key,JsonSerializer.Serialize(payload))).Status;
                async Task<Guid> Accepted(string key,string json,bool duplicate=false)
                {
                    var (code,body)=await SubmitAddressed(client,secret,key,json);
                    Assert.Equal(HttpStatusCode.Accepted,code);
                    Assert.Equal(duplicate,body.GetProperty("duplicate").GetBoolean());
                    return body.GetProperty("messageId").GetGuid();
                }
                var twentyOne=Enumerable.Range(0,19).Select(i=>$"r{i}@example.net").ToArray();
                foreach(var invalid in new object[]
                {
                    AddressedPayload(sender,cc:"copy@example.org"),
                    AddressedPayload(sender,bcc:new object?[]{1}),
                    AddressedPayload(sender,replyTo:new string?[]{null}),
                    AddressedPayload(sender,cc:new{address="copy@example.org"}),
                    AddressedPayload(sender,cc:new[]{"first@EXAMPLE.ORG"}),
                    AddressedPayload(sender,cc:copy,bcc:copy),
                    AddressedPayload(sender,recipients:twentyOne,cc:copy,bcc:copy.Concat(hidden).ToArray()),
                    AddressedPayload(sender,replyTo:Enumerable.Range(0,6).Select(i=>$"r{i}@example.net").ToArray()),
                    AddressedPayload(sender,recipients:Array.Empty<string>(),bcc:hidden),
                    AddressedPayload(sender,cc:new[]{"Name <copy@example.org>"})
                })
                    Assert.Equal(HttpStatusCode.BadRequest,await Status("invalid",invalid));
                foreach(var invalid in new[]{full[..^1]+",\"cc\":[]}",full[..^1]+",\"Cc\":[]}",full[..^1]+",\"attachment\":[]}",full[..^1]+",\"attachments\":{}}"})
                    Assert.Equal(HttpStatusCode.BadRequest,(await SubmitAddressed(client,secret,"invalid",invalid)).Status);

                // An organization that has chosen no transport is refused (002-AC-02).
                var (refused,problem)=await SubmitAddressed(client,secret,"unconfigured",full);
                Assert.Equal(HttpStatusCode.Conflict,refused);
                Assert.Equal("transport_not_configured",problem.GetProperty("code").GetString());
                await Execute($"INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1)");

                foreach(var (cc,bcc) in new (string[]?,string[]?)[]{(["BLOCKED@example.org"],null),(null,["blocked@example.org"])})
                {
                    var (code,body)=await SubmitAddressed(client,secret,"suppressed",JsonSerializer.Serialize(AddressedPayload(sender,cc:cc,bcc:bcc)));
                    Assert.Equal(HttpStatusCode.Conflict,code);
                    Assert.Equal("recipient_suppressed",body.GetProperty("code").GetString());
                }
                // Reply-To is not a recipient, so suppression does not apply to it.
                Assert.Equal(HttpStatusCode.Accepted,await Status("reply-only",AddressedPayload(sender,replyTo:new[]{"blocked@example.org"})));
                await Execute("DELETE FROM email_outbox");

                good=await Accepted("good",full);
                Assert.Equal(good,await Accepted("good",full,duplicate:true));
                foreach(var changed in new[]
                {
                    AddressedPayload(sender,cc:copy.Concat(hidden).ToArray(),replyTo:replies),
                    AddressedPayload(sender,cc:copy,bcc:hidden),
                    AddressedPayload(sender,bcc:hidden,replyTo:replies),
                    AddressedPayload(sender,cc:copy,bcc:hidden.Reverse().ToArray(),replyTo:replies),
                    AddressedPayload(sender,recipients:new[]{"first@example.org","second@example.net","copy@example.org"},bcc:hidden,replyTo:replies)
                })
                {
                    var (code,body)=await SubmitAddressed(client,secret,"good",JsonSerializer.Serialize(changed));
                    Assert.Equal(HttpStatusCode.Conflict,code);
                    Assert.Equal("idempotency_conflict",body.GetProperty("code").GetString());
                }
                Assert.Equal(true,await Scalar($"""
                    SELECT fingerprint_version=3 AND to_count=2 AND cc_count=1 AND reply_to=ARRAY['replies@example.net']
                        AND recipients=ARRAY['first@example.org','second@example.net','copy@example.org','hidden@example.net','secret@example.org']
                    FROM email_outbox WHERE id='{good}'
                    """));
                // Empty lists and null are the same request as omitting the properties.
                var plain=await Accepted("plain",JsonSerializer.Serialize(AddressedPayload(sender)));
                Assert.Equal(plain,await Accepted("plain",JsonSerializer.Serialize(AddressedPayload(sender,
                    cc:Array.Empty<string>(),bcc:Array.Empty<string>(),replyTo:Array.Empty<string>())),duplicate:true));
                Assert.Equal(true,await Scalar($"SELECT fingerprint_version=2 AND to_count IS NULL AND cc_count IS NULL AND reply_to IS NULL FROM email_outbox WHERE id='{plain}'"));
                await Execute($"DELETE FROM email_outbox WHERE id='{plain}'");
                ccBlocked=await Accepted("cc-later",JsonSerializer.Serialize(AddressedPayload(sender,cc:new[]{"later@example.org"})));
                bccBlocked=await Accepted("bcc-later",JsonSerializer.Serialize(AddressedPayload(sender,bcc:new[]{"later@example.net"})));
            }
            Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(actor,"later@example.org",CancellationToken.None));
            Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(actor,"later@example.net",CancellationToken.None));
            // Renaming between acceptance and dispatch changes neither the queued message nor its authorization.
            Assert.Equal(DomainStatus.Success,(await senders.SetDisplayNameAsync(actor,sender,0,"Renamed Later",CancellationToken.None)).Status);

            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            async Task<(string State,string? Reason)> State(Guid id)
            {
                await using var cmd=new NpgsqlCommand($"SELECT state,failure_code FROM email_outbox WHERE id='{id}'",db);
                await using var reader=await cmd.ExecuteReaderAsync(timeout.Token);
                Assert.True(await reader.ReadAsync(timeout.Token));
                return (reader.GetString(0),reader.IsDBNull(1)?null:reader.GetString(1));
            }
            await using(var host=fake is null?Host(dispatchSettings):Host(dispatchSettings).WithWebHostBuilder(builder=>
                builder.ConfigureServices(services=>services.AddSingleton(fake.Trust))))
            {
                using var client=Client(host);
                void VerifyWire(byte[] received)
                {
                    var wire=System.Text.Encoding.ASCII.GetString(received);
                    using(var delivered=MimeKit.MimeMessage.Load(new MemoryStream(received)))
                        Assert.Equal(acceptedName,Assert.Single(delivered.From.Mailboxes).Name);
                    Assert.Contains("\r\nCc: copy@example.org\r\n",wire,StringComparison.Ordinal);
                    Assert.Contains("\r\nReply-To: replies@example.net\r\n",wire,StringComparison.Ordinal);
                    foreach(var value in new[]{"\r\nBcc:","hidden@","secret@"})
                        Assert.DoesNotContain(value,wire,StringComparison.OrdinalIgnoreCase);
                }
                if(certificatePath is not null)
                {
                    var directory=Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR")
                        ?? throw new InvalidOperationException("SMTP acceptance fixture directory is required.");
                    using var certificate=System.Security.Cryptography.X509Certificates.X509CertificateLoader
                        .LoadPkcs12FromFile(certificatePath,"synthetic-lab");
                    var fence=new ApiKeySendFence(tenant,issued.Key!.Id,sender,domain,"sender@mail.test","mail.test",0,0,0,null,null);
                    var expected=OutboundEnvelope.TryCreate(new OutboxLease(new(tenant,good,Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,
                        EmailSubmission.TryCreate(sender,fence.Address,["first@example.org","second@example.net"],"Synthetic SMTP acceptance",
                            "Synthetic body","<p>Synthetic body</p>","good",copy,hidden,replies)!,acceptedName),policy)!;
                    var received=await SmtpTlsAcceptanceTests.ReceiveAsync(listener,certificate,SmtpRelayTls.StartTls,expected,
                        false,true,Guid.Empty,timeout.Token);
                    VerifyWire(received);
                    Directory.CreateDirectory(directory);
                    await File.WriteAllBytesAsync(Path.Combine(directory,"smtp-hosted-roles.eml"),received,timeout.Token);
                    await File.WriteAllTextAsync(Path.Combine(directory,"smtp-hosted-roles.owner"),identity.TxtName,timeout.Token);
                    await File.WriteAllTextAsync(Path.Combine(directory,"smtp-hosted-roles.txt"),protectedKey.PublicKey.TxtValue,timeout.Token);
                }
                Guid[] queued=[good,ccBlocked,bccBlocked];
                while(true)
                {
                    var states=new List<string>();
                    foreach(var id in queued) states.Add((await State(id)).State);
                    if(states.All(x=>x is "sent" or "failed" or "uncertain")) break;
                    await Task.Delay(250,timeout.Token);
                }
                Assert.Equal(("sent",(string?)null),await State(good));
                if(fake is not null)
                {
                    VerifyWire(Assert.Single(fake.Messages));
                    Assert.Equal(5,fake.Commands.Count(x=>x.StartsWith("RCPT TO:",StringComparison.Ordinal)));
                }
                Assert.Equal(("failed","recipient_suppressed"),await State(ccBlocked));
                Assert.Equal(("failed","recipient_suppressed"),await State(bccBlocked));
            }

            // Bounce feedback and suppression apply to a Bcc recipient.
            Assert.Equal(1,await Scalar($"SELECT rystem_api_key_bounce_record('{tenant}','{good}','hidden@example.net',2)"));
            Assert.Equal(true,await Scalar($"SELECT recipient_index=4 AND kind=2 FROM email_recipient_bounces WHERE message_id='{good}'"));
            await Execute($"UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days' WHERE id='{good}'");
            await Execute("SELECT * FROM rystem_api_key_outbox_retention()");
            Assert.Equal(true,await Scalar($"""
                SELECT payload_purged_at IS NOT NULL AND recipients IS NULL AND reply_to IS NULL AND subject IS NULL
                    AND text_body IS NULL AND html_body IS NULL AND from_display_name IS NULL FROM email_outbox WHERE id='{good}'
                """));
            // The submissions above share one minute of the client budget.
            await Execute("DELETE FROM email_api_key_ingress_budget");
            await using(var host=Host(publicSettings))
            {
                using var client=Client(host);
                var (code,body)=await SubmitAddressed(client,secret,"good",full);
                Assert.Equal(HttpStatusCode.Accepted,code);
                Assert.True(body.GetProperty("duplicate").GetBoolean());
                Assert.Equal(good,body.GetProperty("messageId").GetGuid());
                Assert.Equal(HttpStatusCode.Conflict,(await SubmitAddressed(client,secret,"good",
                    JsonSerializer.Serialize(AddressedPayload(sender,cc:copy,bcc:hidden)))).Status);
                (code,body)=await SubmitAddressed(client,secret,"bounced",
                    JsonSerializer.Serialize(AddressedPayload(sender,bcc:new[]{"hidden@example.net"})));
                Assert.Equal(HttpStatusCode.Conflict,code);
                Assert.Equal("recipient_suppressed",body.GetProperty("code").GetString());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapping);
            foreach(var role in roles)
                await Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Fact]
    public async Task Upgrade_from_schema_38_keeps_earlier_messages_replayable_and_dispatchable()
    {
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            await cmd.ExecuteNonQueryAsync();
        }
        await BuildSchemaAsync(db,38);
        var tenant=Guid.NewGuid();
        var admin=Guid.NewGuid();
        var domain=Guid.NewGuid();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic upgrade');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','upgradelab','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        await using var source=NpgsqlDataSource.Create(ScopedConnection);
        // The current stores expect the latest columns, so the old rows are written without them.
        var sender=Guid.NewGuid();
        await Execute($"INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@mail.test')");
        var issued=await OlderSchema.IssueKeyAsync(db,tenant,admin,sender);
        var secret=issued.RevealOnce()!;
        async Task<Guid> Legacy(string key,string? html)
        {
            var submission=EmailSubmission.TryCreate(sender,"sender@mail.test",["first@example.org","second@example.net"],
                "Synthetic SMTP acceptance","Synthetic body",html,key)!;
            await using var cmd=new NpgsqlCommand("""
                SELECT message_id FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'sender@mail.test','mail.test',
                    0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,@idempotency,@fingerprint,
                    ARRAY['first@example.org','second@example.net'],'Synthetic SMTP acceptance','Synthetic body',@html,@version)
                """,db);
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",issued.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("idempotency",key);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            cmd.Parameters.AddWithValue("html",NpgsqlTypes.NpgsqlDbType.Text,(object?)html??DBNull.Value);
            cmd.Parameters.AddWithValue("version",submission.FingerprintVersionNumber);
            return (Guid)(await cmd.ExecuteScalarAsync())!;
        }
        var text=await Legacy("legacy-text",null);
        var html=await Legacy("legacy-html","<p>Synthetic body</p>");

        var roles=new[]{"worker_","enqueue_","sendauth_","ingress_","keyauth_","status_"}.Select(prefix=>prefix+Guid.NewGuid().ToString("N")).ToArray();
        var password=Guid.NewGuid().ToString("N");
        var (worker,enqueue,sendauth,ingress,keyauth,status)=(roles[0],roles[1],roles[2],roles[3],roles[4],roles[5]);
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        try
        {
            foreach(var role in roles)
                await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            await Execute($"""
                GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {worker};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue};
                GRANT EXECUTE ON FUNCTION rystem_api_key_send_snapshot(uuid,uuid,uuid),
                    rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {sendauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_ingress_reserve(integer) TO {ingress};
                GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {keyauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {status};
                """);
            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            var settings=new Dictionary<string,string?>
            {
                ["EmailPublicApi:Enabled"]="true",
                ["EmailOutbox:RetentionEnabled"]="false",
                ["EmailDns:RefreshEnabled"]="false",
                ["ConnectionStrings:PostgresApiKeyIngress"]=ConnectionFor(ingress),
                ["ConnectionStrings:PostgresApiKeyAuthentication"]=ConnectionFor(keyauth),
                ["ConnectionStrings:PostgresApiKeySendAuthorization"]=ConnectionFor(sendauth),
                ["ConnectionStrings:PostgresEmailOutbox"]=ConnectionFor(enqueue),
                ["ConnectionStrings:PostgresOutboxStatus"]=ConnectionFor(status)
            };
            await using(var host=MakeFactory(null).WithWebHostBuilder(builder=>
                builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(settings))))
            {
                using var client=Client(host);
                string Json(string? htmlBody,string[]? cc=null)=>JsonSerializer.Serialize(new {senderId=sender,from="sender@mail.test",
                    recipients=new[]{"first@example.org","second@example.net"},cc,subject="Synthetic SMTP acceptance",textBody="Synthetic body",htmlBody});
                foreach(var (key,body,id) in new[]{("legacy-text",(string?)null,text),("legacy-html",(string?)"<p>Synthetic body</p>",html)})
                {
                    var replay=await SubmitAddressed(client,secret,key,Json(body));
                    Assert.Equal(HttpStatusCode.Accepted,replay.Status);
                    Assert.True(replay.Body.GetProperty("duplicate").GetBoolean());
                    Assert.Equal(id,replay.Body.GetProperty("messageId").GetGuid());
                    Assert.Equal(HttpStatusCode.Conflict,(await SubmitAddressed(client,secret,key,Json(body,["copy@example.org"]))).Status);
                }
                Assert.Equal(HttpStatusCode.Accepted,(await SubmitAddressed(client,secret,"upgraded",Json(null,["copy@example.org"]))).Status);
            }
            await using var runtime=NpgsqlDataSource.Create(ScopedConnection);
            await using var workerStore=new PostgresDeliveryStore(ConnectionFor(worker));
            await workerStore.ValidateAsync(runtime,factory.Services.GetRequiredService<TenantDatabase>());
            var claimed=new List<OutboxLease>();
            while(await workerStore.ClaimAsync([TransportKind.PlatformRelay],CancellationToken.None) is { } lease)
                claimed.Add(lease.Message);
            Assert.Equal(3,claimed.Count);
            foreach(var lease in claimed)
            {
                Assert.Equal(new[]{"first@example.org","second@example.net"},lease.Submission.Recipients);
                Assert.Equal(lease.Reference.MessageId==text || lease.Reference.MessageId==html?[]:new[]{"copy@example.org"},lease.Submission.Cc);
                Assert.Empty(lease.Submission.Bcc);
            }
            // An upgrade repair replays the latest migrations over rows that already use v3.
            await Execute("DELETE FROM rystem_schema_migrations WHERE version>=38");
            await new PostgresAdministratorStore(source).MigrateAsync();
            await using var repaired=new NpgsqlCommand($"""
                SELECT (SELECT count(*) FROM email_outbox WHERE fingerprint_version=3 AND cc_count=1)=1
                    AND (SELECT count(*)=1 AND bool_and(p.pronargs=25) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                        WHERE n.nspname='{schema}' AND p.proname='rystem_api_key_outbox_enqueue')
                """,db);
            Assert.Equal(true,await repaired.ExecuteScalarAsync());
        }
        finally
        {
            foreach(var role in roles)
                await Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Fact]
    public async Task Upgrade_from_schema_39_adds_sender_names_and_keeps_the_enqueue_grant()
    {
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            return await cmd.ExecuteScalarAsync();
        }
        await BuildSchemaAsync(db,39);
        var tenant=Guid.NewGuid();
        var admin=Guid.NewGuid();
        var domain=Guid.NewGuid();
        var sender=Guid.NewGuid();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic upgrade');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','upgradelab','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@mail.test');
            """);
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        await using var source=NpgsqlDataSource.Create(ScopedConnection);
        await using var scoped=new TenantDatabase(source,null);
        var actor=new MembershipActor(tenant,admin,0);
        var issued=await OlderSchema.IssueKeyAsync(db,tenant,admin,sender);
        var submission=EmailSubmission.TryCreate(sender,"sender@mail.test",["first@example.org"],"Subject","Body","queued")!;
        Guid queued;
        await using(var cmd=new NpgsqlCommand("""
            SELECT message_id FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'sender@mail.test','mail.test',
                0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,'queued',@fingerprint,
                ARRAY['first@example.org'],'Subject','Body',NULL::text,1,NULL,NULL,NULL)
            """,db))
        {
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",issued.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            queued=(Guid)(await cmd.ExecuteScalarAsync())!;
        }
        var roles=new[]{"worker_","enqueue_","retention_"}.Select(prefix=>prefix+Guid.NewGuid().ToString("N")).ToArray();
        var password=Guid.NewGuid().ToString("N");
        var (worker,enqueue,retention)=(roles[0],roles[1],roles[2]);
        // The unsubscribe option of schema 67 changed the signature; the migration moves the grant with it.
        const string oldSignature="rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])";
        const string enqueueSignature="rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea)";
        try
        {
            foreach(var role in roles)
                await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            // Grants as a running schema 39 deployment holds them.
            await Execute($"""
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_worker_claim(),
                    rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint),
                    rystem_api_key_outbox_worker_complete(uuid,uuid,uuid,integer) TO {worker};
                GRANT EXECUTE ON FUNCTION {oldSignature} TO {enqueue};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_retention() TO {retention};
                """);

            using var initialized=Client();
            Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
            Assert.Equal(PostgresAdministratorStore.SchemaVersion,await Scalar("SELECT max(version) FROM rystem_schema_migrations"));
            Assert.Equal(true,await Scalar($"SELECT display_name IS NULL AND profile_version=0 AND version=0 FROM email_senders WHERE id='{sender}'"));
            Assert.Equal(true,await Scalar($"SELECT from_display_name IS NULL AND state='pending' FROM email_outbox WHERE id='{queued}'"));
            Assert.Equal(true,await Scalar($"""
                SELECT has_function_privilege('{enqueue}','{enqueueSignature}','EXECUTE')
                    AND has_function_privilege('{retention}','rystem_api_key_outbox_retention()','EXECUTE')
                    AND to_regprocedure('{schema}.rystem_api_key_outbox_worker_claim()') IS NULL
                    AND NOT has_function_privilege('{worker}','{schema}.rystem_delivery_claim(integer[])','EXECUTE')
                """));
            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            var tenantDatabase=factory.Services.GetRequiredService<TenantDatabase>();
            await using var runtime=NpgsqlDataSource.Create(ScopedConnection);
            await using(var stale=new PostgresDeliveryStore(ConnectionFor(worker)))
                await Assert.ThrowsAsync<InvalidOperationException>(()=>stale.ValidateAsync(runtime,tenantDatabase));
            await Execute($"GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {worker}");
            await Execute($"GRANT EXECUTE ON FUNCTION rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue}");

            var names=new PostgresSenderStore(scoped,policy);
            Assert.Equal(DomainStatus.Success,(await names.SetDisplayNameAsync(actor,sender,0,"Upgraded Sender",CancellationToken.None)).Status);
            var lease=EmailSubmission.TryCreate(sender,"sender@mail.test",["first@example.org"],"Subject","Body","after")!;
            await using var outbox=new PostgresEmailOutboxStore(ConnectionFor(enqueue));
            await outbox.ValidateAsync(runtime,tenantDatabase,CancellationToken.None);
            var fence=new ApiKeySendFence(tenant,issued.Id,sender,domain,"sender@mail.test","mail.test",0,0,0,null,null);
            var after=await new EmailOutboxService(outbox,policy).EnqueueAsync(fence,lease,CancellationToken.None);
            Assert.Equal(OutboxEnqueueStatus.Enqueued,after.Status);
            await using var workerStore=new PostgresDeliveryStore(ConnectionFor(worker));
            await workerStore.ValidateAsync(runtime,tenantDatabase);
            var claimed=new Dictionary<Guid,string?>();
            while(await workerStore.ClaimAsync([TransportKind.PlatformRelay],CancellationToken.None) is { } next)
                claimed.Add(next.Reference.MessageId,next.Message.FromDisplayName);
            Assert.Equal(2,claimed.Count);
            Assert.Null(claimed[queued]);
            Assert.Equal("Upgraded Sender",claimed[after.MessageId!.Value]);
            // Replaying the migration over populated rows keeps them.
            await Execute("DELETE FROM rystem_schema_migrations WHERE version>=40");
            await new PostgresAdministratorStore(source).MigrateAsync();
            Assert.Equal(true,await Scalar($"""
                SELECT (SELECT display_name='Upgraded Sender' AND profile_version=1 FROM email_senders WHERE id='{sender}')
                    AND (SELECT from_display_name='Upgraded Sender' FROM email_outbox WHERE id='{after.MessageId}')
                """));
        }
        finally
        {
            foreach(var role in roles)
                await Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Fact]
    public async Task Hosted_postfix_lab_dispatches_queued_message_once_and_blocks_stale_or_suppressed_messages()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_LAB_HOST") is not { } relay) return;
        Assert.Equal("172.30.234.10",relay);
        var directory=Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR")
            ?? throw new InvalidOperationException("Postfix fixture directory is required.");
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        var tenant=Guid.NewGuid();
        var admin=Guid.NewGuid();
        var domain=Guid.NewGuid();
        var identity=new DkimKeyIdentity(tenant,domain,Guid.NewGuid(),"mail.test");
        var wrapping=RandomNumberGenerator.GetBytes(32);
        using var protector=new DkimKeyProtector("synthetic",wrapping);
        var protectedKey=protector.Generate(identity);
        var roles=new[]{"worker_","signer_","enqueue_","sendauth_","ingress_","keyauth_","status_"}.Select(prefix=>prefix+Guid.NewGuid().ToString("N")).ToArray();
        var password=Guid.NewGuid().ToString("N");
        var (worker,signer,enqueue,sendauth,ingress,keyauth,status)=(roles[0],roles[1],roles[2],roles[3],roles[4],roles[5],roles[6]);
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            await cmd.ExecuteNonQueryAsync();
        }
        try
        {
            foreach(var role in roles)
                await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            await Execute($"""
                GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {worker};
                GRANT EXECUTE ON FUNCTION rystem_dkim_signing_snapshot(uuid,uuid),
                    rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint) TO {signer};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue};
                GRANT EXECUTE ON FUNCTION rystem_api_key_send_snapshot(uuid,uuid,uuid),
                    rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {sendauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_ingress_reserve(integer) TO {ingress};
                GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {keyauth};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {status};
                INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic dispatch lab');
                INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
                INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                    VALUES ('{tenant}','{admin}','labadmin','unused',false,0);
                INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                    VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
                """);
            await using(var keyCommand=new NpgsqlCommand("""
                INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                    publication_version,publication_verified_until,publication_domain_version)
                VALUES (@tenant,@domain,@key,@public,@wrapping,@envelope,'active',0,clock_timestamp()+interval '1 hour',0)
                """,db))
            {
                keyCommand.Parameters.AddWithValue("tenant",tenant);
                keyCommand.Parameters.AddWithValue("domain",domain);
                keyCommand.Parameters.AddWithValue("key",identity.KeyId);
                keyCommand.Parameters.AddWithValue("public",protectedKey.PublicKey.PublicKey);
                keyCommand.Parameters.AddWithValue("wrapping",protectedKey.WrappingKeyId);
                keyCommand.Parameters.AddWithValue("envelope",protectedKey.Envelope);
                await keyCommand.ExecuteNonQueryAsync();
            }
            var actor=new MembershipActor(tenant,admin,0);
            var policy=factory.Services.GetRequiredService<DomainAdmissionPolicy>();
            var runtime=factory.Services.GetRequiredService<NpgsqlDataSource>();
            var scoped=factory.Services.GetRequiredService<TenantDatabase>();
            var senderStore=new PostgresSenderStore(scoped,policy);
            var sender=(await senderStore.CreateAsync(actor,domain,"sender@mail.test",CancellationToken.None)).Sender!.Identity.Id;
            var keys=new PostgresApiKeyStore(scoped,policy);
            var activeIssue=await keys.IssueAsync(actor,"Active lab",30,[new("email.send",GrantTarget.Sender,sender)],CancellationToken.None);
            Assert.Equal(DomainStatus.Success,activeIssue.Status);
            var active=activeIssue.Key!;
            var secret=activeIssue.Credential!.RevealOnce()!;
            var revoked=(await keys.IssueAsync(actor,"Revoked lab",30,[new("email.send",GrantTarget.Sender,sender)],CancellationToken.None)).Key!;
            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            await using var authStore=new PostgresApiKeySendAuthorizationStore(ConnectionFor(sendauth));
            await using var outboxStore=new PostgresEmailOutboxStore(ConnectionFor(enqueue));
            await authStore.ValidateAsync(runtime,scoped);
            await outboxStore.ValidateAsync(runtime,scoped);
            var auth=new ApiKeySendAuthorizationService(authStore,policy);
            var outbox=new EmailOutboxService(outboxStore,policy);
            const string publicRoute="/api/email/messages";
            var publicSettings=new Dictionary<string,string?>
            {
                ["EmailPublicApi:Enabled"]="true",
                ["EmailOutbox:RetentionEnabled"]="false",
                ["EmailDns:RefreshEnabled"]="false",
                ["ConnectionStrings:PostgresApiKeyIngress"]=ConnectionFor(ingress),
                ["ConnectionStrings:PostgresApiKeyAuthentication"]=ConnectionFor(keyauth),
                ["ConnectionStrings:PostgresApiKeySendAuthorization"]=ConnectionFor(sendauth),
                ["ConnectionStrings:PostgresEmailOutbox"]=ConnectionFor(enqueue),
                ["ConnectionStrings:PostgresOutboxStatus"]=ConnectionFor(status)
            };
            WebApplicationFactory<Program> PublicHost()=>MakeFactory(null).WithWebHostBuilder(builder=>
                builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(publicSettings)));
            async Task<(Guid Id,bool Duplicate)> PublicSubmit(HttpClient client,EmailSubmission submission,CancellationToken ct)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,publicRoute)
                {
                    Content=JsonContent.Create(new {senderId=submission.SenderId,from=submission.From,
                        recipients=submission.Recipients,subject=submission.Subject,textBody=submission.TextBody,
                        htmlBody=submission.HtmlBody})
                };
                request.Headers.Authorization=new("Bearer",secret);
                request.Headers.Add("Idempotency-Key",submission.IdempotencyKey);
                using var response=await client.SendAsync(request,ct);
                Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore==true);
                var body=await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
                var id=body.GetProperty("messageId").GetGuid();
                Assert.Equal(publicRoute+"/"+id.ToString("D"),response.Headers.Location?.OriginalString);
                return (id,body.GetProperty("duplicate").GetBoolean());
            }
            async Task VerifyPublicStatus(HttpClient client,Guid id,string expectedState,int expectedAttempts,CancellationToken ct)
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,publicRoute+"/"+id.ToString("D"));
                request.Headers.Authorization=new("Bearer",secret);
                using var response=await client.SendAsync(request,ct);
                Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore==true);
                var body=await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
                Assert.Equal(id,body.GetProperty("messageId").GetGuid());
                Assert.Equal(expectedState,body.GetProperty("state").GetString());
                Assert.Equal(expectedAttempts,body.GetProperty("attemptCount").GetInt32());
                Assert.Equal(0,body.GetProperty("hardBounces").GetInt32());
            }
            async Task<(Guid Id,EmailSubmission Submission,ApiKeySendFence Fence)> Queue(Guid key,DateTimeOffset expires,
                string idempotency,string[] recipients,bool throughPublicApi=false,string? htmlBody=null)
            {
                var fence=await auth.AuthorizeAsync(new AuthenticatedApiKey(tenant,key,expires),sender,"sender@mail.test",CancellationToken.None);
                Assert.NotNull(fence);
                var submission=EmailSubmission.TryCreate(sender,fence.Address,recipients,"Synthetic Postfix acceptance",
                    "Synthetic body\nSecond line è",htmlBody,idempotency)!;
                if(throughPublicApi)
                {
                    await using var publicHost=PublicHost();
                    using var client=Client(publicHost);
                    var submitted=await PublicSubmit(client,submission,CancellationToken.None);
                    Assert.False(submitted.Duplicate);
                    await VerifyPublicStatus(client,submitted.Id,"pending",0,CancellationToken.None);
                    return (submitted.Id,submission,fence);
                }
                var result=await outbox.EnqueueAsync(fence,submission,CancellationToken.None);
                Assert.Equal(OutboxEnqueueStatus.Enqueued,result.Status);
                return (result.MessageId!.Value,submission,fence);
            }
            var good=await Queue(active.Id,active.ExpiresAt,"hosted-good",["first@lab.test","second@lab.test"],
                throughPublicApi:true,htmlBody:"<p>Synthetic HTML</p>");
            var stale=await Queue(revoked.Id,revoked.ExpiresAt,"hosted-revoked",["first@lab.test"]);
            var blocked=await Queue(active.Id,active.ExpiresAt,"hosted-blocked",["unknown@lab.test"]);
            await keys.RevokeAsync(actor,revoked.Id,CancellationToken.None);
            var suppressions=new PostgresRecipientSuppressionStore(scoped);
            Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(actor,"unknown@lab.test",CancellationToken.None));
            var settings=new Dictionary<string,string?>
            {
                ["EmailOutbox:DispatchEnabled"]="true",["EmailDkim:Enabled"]="true",
                ["EmailDkim:WrappingKeyId"]="synthetic",["EmailDkim:WrappingKeyBase64"]=Convert.ToBase64String(wrapping),
                ["EmailSmtp:Host"]=relay,["EmailSmtp:Port"]="25",["EmailSmtp:Tls"]="StartTls",
                ["ConnectionStrings:PostgresOutboxWorker"]=ConnectionFor(worker),
                ["ConnectionStrings:PostgresDkimSigning"]=ConnectionFor(signer)
            };
            foreach(var pair in publicSettings) settings.Add(pair.Key,pair.Value);
            WebApplicationFactory<Program> Host()=>MakeFactory(null).WithWebHostBuilder(builder=>
                builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(settings)));
            async Task<(string State,string? Reason,int Attempts)> State(Guid id,CancellationToken ct)
            {
                await using var cmd=new NpgsqlCommand("SELECT state,failure_code,attempt_count FROM email_outbox WHERE id=@id",db);
                cmd.Parameters.AddWithValue("id",id);
                await using var reader=await cmd.ExecuteReaderAsync(ct);
                Assert.True(await reader.ReadAsync(ct));
                return (reader.GetString(0),reader.IsDBNull(1)?null:reader.GetString(1),reader.GetInt32(2));
            }
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using(var host=Host())
            {
                using var client=Client(host);
                Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health",timeout.Token)).StatusCode);
                while(true)
                {
                    var states=new[]{await State(good.Id,timeout.Token),await State(stale.Id,timeout.Token),await State(blocked.Id,timeout.Token)};
                    if(states.All(x=>x.State is "sent" or "failed" or "uncertain")) break;
                    await Task.Delay(250,timeout.Token);
                }
                Assert.Equal(("sent",(string?)null,1),await State(good.Id,timeout.Token));
                Assert.Equal(("failed","authorization_denied",1),await State(stale.Id,timeout.Token));
                Assert.Equal(("failed","recipient_suppressed",1),await State(blocked.Id,timeout.Token));
            }
            // Restart with the same persisted database. Give the worker an idle poll interval.
            await using(var restarted=Host())
            {
                using var client=Client(restarted);
                Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health",timeout.Token)).StatusCode);
                await Task.Delay(TimeSpan.FromSeconds(6),timeout.Token);
                Assert.Equal(("sent",(string?)null,1),await State(good.Id,timeout.Token));
                Assert.Equal(("failed","authorization_denied",1),await State(stale.Id,timeout.Token));
                Assert.Equal(("failed","recipient_suppressed",1),await State(blocked.Id,timeout.Token));
                await VerifyPublicStatus(client,good.Id,"accepted_by_transport",1,timeout.Token);
                var publicReplay=await PublicSubmit(client,good.Submission,timeout.Token);
                Assert.Equal(good.Id,publicReplay.Id);
                Assert.True(publicReplay.Duplicate);
                await VerifyPublicStatus(client,good.Id,"accepted_by_transport",1,timeout.Token);
            }
            var replay=await outbox.EnqueueAsync(good.Fence,good.Submission,timeout.Token);
            Assert.Equal(OutboxEnqueueStatus.Duplicate,replay.Status);
            Assert.Equal(good.Id,replay.MessageId);
            // Expected unsigned content derives from the persisted ID. Independent verification
            // of the actual delivered signature uses only the public key, not another signature.
            var expected=new MimeKitEmailComposer(policy).Compose(new OutboxLease(new(tenant,good.Id,Guid.NewGuid()),
                DateTimeOffset.UtcNow.AddMinutes(2),1,good.Fence,good.Submission),DateTimeOffset.UtcNow)!;
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory,"hosted.eml"),expected.CopyMime(),timeout.Token);
            await File.WriteAllTextAsync(Path.Combine(directory,"hosted.owner"),identity.TxtName,timeout.Token);
            await File.WriteAllTextAsync(Path.Combine(directory,"hosted.txt"),protectedKey.PublicKey.TxtValue,timeout.Token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapping);
            foreach(var role in roles)
                await Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Fact]
    public async Task Local_dsn_intake_is_opt_in_and_requires_separate_validated_roles()
    {
        if(!OperatingSystem.IsLinux()) return;
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        var resolver="dsnresolver_"+Guid.NewGuid().ToString("N");
        var bounce="dsnbounce_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-host-");
        File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using(var setup=new NpgsqlCommand($"""
            CREATE ROLE {resolver} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            CREATE ROLE {bounce} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {resolver},{bounce};
            GRANT EXECUTE ON FUNCTION rystem_api_key_feedback_resolve(uuid) TO {resolver};
            GRANT EXECUTE ON FUNCTION rystem_api_key_bounce_record(uuid,uuid,text,integer) TO {bounce};
            """,db))
            await setup.ExecuteNonQueryAsync();
        try
        {
            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            var settings=new Dictionary<string,string?>
            {
                ["EmailDsn:IntakeEnabled"]="true",
                ["EmailDsn:CollectorId"]="synthetic",
                ["EmailDsn:AttestationKeyBase64"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["EmailDsn:SocketDirectory"]=dir.FullName,
                ["ConnectionStrings:PostgresFeedbackCorrelation"]=ConnectionFor(resolver),
                ["ConnectionStrings:PostgresRecipientBounce"]=ConnectionFor(bounce)
            };
            WebApplicationFactory<Program> Host(Dictionary<string,string?> overrides)
            {
                var values=new Dictionary<string,string?>(settings);
                foreach(var pair in overrides) values[pair.Key]=pair.Value;
                return MakeFactory(null).WithWebHostBuilder(builder=>
                    builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(values)));
            }
            foreach(var overrides in new Dictionary<string,string?>[]
            {
                new(){["Administration:Enabled"]="false"},
                new(){["EmailDsn:AttestationKeyBase64"]="invalid"},
                new(){["ConnectionStrings:PostgresFeedbackCorrelation"]=ScopedConnection},
                new(){["ConnectionStrings:PostgresRecipientBounce"]=ConnectionFor(resolver)},
                new(){["EmailDsn:SocketDirectory"]="relative"}
            })
            {
                await using var invalid=Host(overrides);
                Assert.ThrowsAny<Exception>(()=>invalid.CreateClient());
            }
            await using(var host=Host(new()))
            {
                using var client=Client(host);
                Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health")).StatusCode);
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var socket=new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                    System.Net.Sockets.SocketType.Stream,System.Net.Sockets.ProtocolType.Unspecified);
                await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(dir.FullName,"dsn.sock")),deadline.Token);
                using var stream=new System.Net.Sockets.NetworkStream(socket,ownsSocket:false);
                // Structurally framed but unauthenticated input must be rejected.
                await stream.WriteAsync(new byte[]{1,0,0,0,42},deadline.Token);
                socket.Shutdown(System.Net.Sockets.SocketShutdown.Send);
                var reply=new byte[1];
                await stream.ReadExactlyAsync(reply,deadline.Token);
                Assert.Equal((byte)0,reply[0]);
            }
        }
        finally
        {
            await using var cleanup=new NpgsqlCommand($"DROP OWNED BY {resolver},{bounce}; DROP ROLE {resolver},{bounce}",db);
            await cleanup.ExecuteNonQueryAsync();
            dir.Delete(recursive:true);
        }
    }

    [Fact]
    public Task Hosted_dsn_intake_applies_authenticated_feedback_monotonically_and_only_to_correlated_tenant() =>
        VerifyHostedDsnAsync(null);

    [Fact]
    public async Task Real_postfix_permanent_dsn_matches_independent_lab_outcome_through_hosted_postgres()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_HARD_SNAPSHOT_DIR") is not { } directory) return;
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux Postfix lab required.");
        await VerifyHostedDsnAsync(directory);
    }

    [Fact]
    public async Task Native_postfix_dsn_preserves_fenced_outbox_envid()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_NATIVE_SNAPSHOT_DIR") is not { } directory) return;
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux Postfix lab required.");
        await VerifyHostedDsnAsync(directory,native:true);
    }

    [Fact]
    public async Task Native_mixed_postfix_dsn_preserves_fenced_outbox_envid()
    {
        if(Environment.GetEnvironmentVariable("POSTFIX_NATIVE_MIXED_DIR") is not { } directory) return;
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux Postfix lab required.");
        await VerifyHostedDsnAsync(directory,native:true,mixed:true);
    }

    private async Task VerifyHostedDsnAsync(string? labDirectory,bool native=false,bool mixed=false)
    {
        if(!OperatingSystem.IsLinux()) return;
        using var initialized=Client();
        Assert.Equal(HttpStatusCode.OK,(await initialized.GetAsync("/api/health")).StatusCode);
        var roles=new[]{"resolver_","bounce_","worker_","enqueue_","status_"}.Select(x=>x+Guid.NewGuid().ToString("N")).ToArray();
        var (resolver,bounce,worker,enqueue,status)=(roles[0],roles[1],roles[2],roles[3],roles[4]);
        var password=Guid.NewGuid().ToString("N");
        var key=RandomNumberGenerator.GetBytes(32);
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-e2e-");
        File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        await using var db=new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            await using var command=new NpgsqlCommand(sql,db);
            await command.ExecuteNonQueryAsync();
        }
        try
        {
            foreach(var role in roles)
                await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            await Execute($"""
                GRANT EXECUTE ON FUNCTION rystem_api_key_feedback_resolve(uuid) TO {resolver};
                GRANT EXECUTE ON FUNCTION rystem_api_key_bounce_record(uuid,uuid,text,integer) TO {bounce};
                GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {worker};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue};
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {status};
                """);
            string ConnectionFor(string role)=>new NpgsqlConnectionStringBuilder(ScopedConnection){Username=role,Password=password}.ConnectionString;
            var runtime=factory.Services.GetRequiredService<NpgsqlDataSource>();
            var scoped=factory.Services.GetRequiredService<TenantDatabase>();
            var policy=factory.Services.GetRequiredService<DomainAdmissionPolicy>();
            var senders=new PostgresSenderStore(scoped,policy);
            var keys=new PostgresApiKeyStore(scoped,policy);
            async Task<(ApiKeySendFence Fence,DkimHandoffRevision Revision,AuthenticatedApiKey Identity)> Seed(string domainName)
            {
                var tenant=Guid.NewGuid();
                var admin=Guid.NewGuid();
                var domain=Guid.NewGuid();
                var signing=Guid.NewGuid();
                await Execute($"""
                    INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic DSN {domainName}');
                    INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
                    INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                        VALUES ('{tenant}','{admin}','labadmin','unused',false,0);
                    INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                        VALUES ('{tenant}','{domain}','{domainName}',repeat('x',84),true,clock_timestamp()+interval '1 hour');
                    INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                        publication_version,publication_verified_until,publication_domain_version)
                        VALUES ('{tenant}','{domain}','{signing}','synthetic','test',decode(repeat('00',30),'hex'),
                            'active',0,clock_timestamp()+interval '1 hour',0);
                    """);
                var actor=new MembershipActor(tenant,admin,0);
                var from="sender@"+domainName;
                var sender=(await senders.CreateAsync(actor,domain,from,CancellationToken.None)).Sender!.Identity.Id;
                var api=(await keys.IssueAsync(actor,"Synthetic DSN",30,[new("email.send",GrantTarget.Sender,sender)],CancellationToken.None)).Key!;
                return (new(tenant,api.Id,sender,domain,from,domainName,0,0,0,null,null),
                    new(tenant,domain,signing,0,0),new(tenant,api.Id,api.ExpiresAt));
            }
            var primary=await Seed("mail.test");
            var foreign=await Seed("other.test");
            await using var workerStore=new PostgresDeliveryStore(ConnectionFor(worker));
            await using var enqueueStore=new PostgresEmailOutboxStore(ConnectionFor(enqueue));
            await using var statusStore=new PostgresOutboxStatusStore(ConnectionFor(status));
            await workerStore.ValidateAsync(runtime,scoped);
            await enqueueStore.ValidateAsync(runtime,scoped);
            await statusStore.ValidateAsync(runtime,scoped);
            Task<DeliveryLease?> Claim()=>workerStore.ClaimAsync([TransportKind.PlatformRelay],CancellationToken.None);
            async Task<Guid?> Begin(DeliveryLease claimed)
            {
                // No route means that the message ended before anything could be sent.
                if(await workerStore.RouteAsync(claimed.Reference,CancellationToken.None) is not { } route) return null;
                return (await workerStore.BeginAsync(claimed.Reference,primary.Revision,route.Revision,CancellationToken.None))
                    ?.FeedbackToken;
            }
            var outbox=new EmailOutboxService(enqueueStore,policy);
            var statuses=new OutboxStatusService(statusStore);
            var address=labDirectory is null?"Person@example.net":"first@lab.test";
            var second=mixed?"second@lab.test":"second@example.net";
            async Task<OutboxEnqueueResult> Queue(ApiKeySendFence fence,string idempotency,params string[] recipients)=>
                await outbox.EnqueueAsync(fence,EmailSubmission.TryCreate(fence.SenderId,fence.Address,recipients,
                    "Synthetic DSN acceptance","Synthetic body",idempotency)!,CancellationToken.None);
            var original=await Queue(primary.Fence,"original",native && !mixed?[address]:[address,second]);
            Assert.Equal(OutboxEnqueueStatus.Enqueued,original.Status);
            var id=original.MessageId!.Value;
            var lease=await Claim();
            Assert.NotNull(lease);
            Assert.Equal(id,lease.Reference.MessageId);
            var token=await Begin(lease);
            Assert.NotNull(token);
            byte[]? realWire=null;
            RelayOutcomeEvidence? nativeEvidence=null;
            if(labDirectory is not null && !native)
            {
                // Test-owner fixture bridge ONLY: the actual lab SMTP submission
                // predates this isolated database. Bind its independently captured
                // token to this fenced handoff; do not infer a token from MIME.
                var fields=File.ReadAllLines(Path.Combine(labDirectory,"identity.txt"));
                Assert.Equal(3,fields.Length);
                var captured=Guid.ParseExact(fields[2],"N");
                Assert.NotEqual(Guid.Empty,captured);
                await using var bridge=new NpgsqlCommand(
                    "UPDATE email_outbox_deliveries SET return_path_token=@captured WHERE message_id=@id AND tenant_id=@tenant AND return_path_token=@original",db);
                bridge.Parameters.AddWithValue("captured",captured);
                bridge.Parameters.AddWithValue("id",id);
                bridge.Parameters.AddWithValue("tenant",primary.Fence.TenantId);
                bridge.Parameters.AddWithValue("original",token.Value);
                Assert.Equal(1,await bridge.ExecuteNonQueryAsync());
                token=captured;
                realWire=File.ReadAllBytes(Path.Combine(labDirectory,"hard-dsn.eml"));
            }
            var settings=new Dictionary<string,string?>
            {
                ["EmailDsn:IntakeEnabled"]="true",["EmailDsn:CollectorId"]="synthetic",
                ["EmailDsn:AttestationKeyBase64"]=Convert.ToBase64String(key),
                ["EmailDsn:SocketDirectory"]=dir.FullName,
                ["ConnectionStrings:PostgresFeedbackCorrelation"]=ConnectionFor(resolver),
                ["ConnectionStrings:PostgresRecipientBounce"]=ConnectionFor(bounce)
            };
            await using var host=MakeFactory(null).WithWebHostBuilder(builder=>
                builder.ConfigureAppConfiguration((_,config)=>config.AddInMemoryCollection(settings)));
            using var client=Client(host);
            Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/health")).StatusCode);
            using var producer=new HmacRelayAttestationProducer("synthetic",key,TimeProvider.System);
            var delivery=new DsnLocalDeliveryClient(dir.FullName);
            byte[] Report(Guid correlation,string? recipient=null,byte action=1,string enhanced="5.1.1",string? claimedStatus=null)
            {
                recipient??=address;
                var wire=RelayAttestationTests.Wire(correlation,recipient,action==2?"delayed":"failed",enhanced);
                // Keep the independent fixture producer for the deliberately contradictory negative control.
                if(claimedStatus is not null)
                    return RelayAttestationTests.Packet(key,correlation,wire,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        "synthetic",recipient,action,claimedStatus);
                return producer.Create(new(correlation,[new(recipient,action==2?DsnAction.Delayed:DsnAction.Failed,enhanced)]),wire)!;
            }
            async Task<byte> Send(byte[] packet)
            {
                var result=await delivery.SendAsync(packet,CancellationToken.None);
                return result switch
                {
                    DsnDeliveryResult.Rejected=>0,DsnDeliveryResult.Applied=>1,DsnDeliveryResult.Retry=>2,_=>255
                };
            }
            async Task<(int Temporary,int Hard)> Counts()
            {
                var current=await statuses.ReadAsync(primary.Identity,id,CancellationToken.None);
                Assert.NotNull(current);
                return (current.TemporaryBounces,current.HardBounces);
            }
            var hard=Report(token.Value);
            // Real fenced handoff is in progress. Do not acknowledge early feedback.
            Assert.Equal((byte)2,await Send(hard));
            Assert.Equal((0,0),await Counts());
            if(native)
            {
                // Use the fenced database token without modifying the outbox row.
                // Lab-only key and signed MIME; current-key signer acceptance is separate (#93).
                var relay=Environment.GetEnvironmentVariable("POSTFIX_LAB_HOST");
                Assert.Equal("172.30.234.10",relay);
                var unsigned=new MimeKitEmailComposer(policy).Compose(lease.Message,DateTimeOffset.UtcNow);
                Assert.NotNull(unsigned);
                using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
                var identity=new DkimKeyIdentity(primary.Fence.TenantId,primary.Fence.DomainId,
                    primary.Revision.KeyId,primary.Fence.DomainName);
                var signature=new DkimMimeSigner(protector).Sign(unsigned.CopyMime(),protector.Generate(identity),identity,primary.Fence.Address);
                var message=unsigned.WithSignedMime(signature);
                var transport=new MailKitEmailTransport(new(relay!,25,SmtpRelayTls.StartTls,dsnReturnPath:"feedback@lab.test"));
                using var sendDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(50));
                var sent=await transport.DeliverAsync(new(message,null,message.Envelope.Recipients),
                    _=>Task.FromResult<HandoffGrant?>(new(token.Value,message.Envelope.Recipients)),sendDeadline.Token);
                Assert.True(sent.HandedOff);
                Assert.All(sent.Recipients,x=>Assert.Equal(RecipientState.Accepted,x.State));
            }
            // Native branch requires positive actual SMTP acceptance; old scenarios remain synthetic.
            Assert.True(await workerStore.CompleteAsync(lease.Reference,
                lease.Ordinals.Select(x=>new RecipientResult(x,RecipientState.Accepted)).ToArray(),null,TimeSpan.Zero,
                CancellationToken.None));
            if(native)
            {
                if(mixed)
                {
                    var capture=await CaptureNativeMixedPostfixDsnAsync(labDirectory!,token.Value);
                    realWire=capture.Wire;
                    nativeEvidence=capture.Evidence;
                }
                else realWire=await CaptureNativePostfixDsnAsync(labDirectory!,token.Value);
                await using var verify=new NpgsqlCommand("SELECT return_path_token FROM email_outbox_deliveries WHERE message_id=@id AND tenant_id=@tenant",db);
                verify.Parameters.AddWithValue("id",id);
                verify.Parameters.AddWithValue("tenant",primary.Fence.TenantId);
                Assert.Equal(token.Value,(Guid)(await verify.ExecuteScalarAsync())!);
            }
            var previouslyQueued=await Queue(primary.Fence,"queued-before-bounce",address);
            Assert.Equal(OutboxEnqueueStatus.Enqueued,previouslyQueued.Status);
            var tampered=(byte[])hard.Clone();
            tampered[^1]^=1;
            Assert.Equal((byte)0,await Send(tampered));
            Assert.Equal((byte)0,await Send(Report(token.Value,claimedStatus:"5.7.1")));
            Assert.Equal((byte)0,await Send(Report(token.Value,recipient:"outsider@example.net")));
            Assert.Equal((byte)2,await Send(Report(Guid.NewGuid())));
            Assert.Equal((0,0),await Counts());

            var delayed=Report(token.Value,action:2,enhanced:"4.2.0");
            Assert.Equal((byte)1,await Send(delayed));
            Assert.Equal((1,0),await Counts());
            if(realWire is null)
                Assert.Equal((byte)1,await Send(hard));
            else
                await DeliverCapturedDsnAsync(dir.FullName,key,nativeEvidence ?? new(token.Value,[new(address,DsnAction.Failed,"5.1.1")]),realWire);
            Assert.Equal((0,1),await Counts());
            // Replaying older temporary and identical hard evidence cannot downgrade or repeat audit.
            async Task<DateTimeOffset> RecordedAt()
            {
                await using var command=new NpgsqlCommand("SELECT b.recorded_at,o.recipients[b.recipient_index] FROM email_recipient_bounces b JOIN email_outbox o ON o.tenant_id=b.tenant_id AND o.id=b.message_id WHERE b.message_id=@id AND b.tenant_id=@tenant",db);
                command.Parameters.AddWithValue("id",id);
                command.Parameters.AddWithValue("tenant",primary.Fence.TenantId);
                await using var reader=await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                var value=reader.GetFieldValue<DateTimeOffset>(0);
                Assert.Equal(address,reader.GetString(1),ignoreCase:true);
                Assert.False(await reader.ReadAsync());
                return value;
            }
            var recorded=await RecordedAt();
            Assert.Equal((byte)1,await Send(hard));
            if(realWire is not null)
            {
                var actual=producer.Create(nativeEvidence ?? new(token.Value,[new(address,DsnAction.Failed,"5.1.1")]),realWire);
                Assert.NotNull(actual);
                Assert.Equal((byte)1,await Send(actual));
            }
            Assert.Equal((byte)1,await Send(delayed));
            Assert.Equal((0,1),await Counts());
            Assert.Equal(recorded,await RecordedAt());
            Assert.Equal(OutboxEnqueueStatus.RecipientSuppressed,(await Queue(primary.Fence,"blocked",address.ToUpperInvariant())).Status);
            var blocked=await Claim();
            Assert.NotNull(blocked);
            Assert.Equal(previouslyQueued.MessageId,blocked.Reference.MessageId);
            Assert.Null(await Begin(blocked));
            var blockedStatus=await statuses.ReadAsync(primary.Identity,blocked.Reference.MessageId,CancellationToken.None);
            Assert.NotNull(blockedStatus);
            Assert.Equal(OutboxMessageState.Failed,blockedStatus.State);
            Assert.Equal(OutboxMessageFailure.RecipientSuppressed,blockedStatus.Failure);
            Assert.Null(await statuses.ReadAsync(foreign.Identity,id,CancellationToken.None));
            Assert.Equal(OutboxEnqueueStatus.Enqueued,(await Queue(foreign.Fence,"allowed",address)).Status);
            Assert.Equal(OutboxEnqueueStatus.Enqueued,(await Queue(primary.Fence,"unaffected",second)).Status);

            await using(var suppression=new NpgsqlCommand("""
                SELECT tenant_id,address,source_message_id,release_allowed
                FROM email_recipient_suppressions
                """,db))
            await using(var reader=await suppression.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(primary.Fence.TenantId,reader.GetGuid(0));
                Assert.Equal(address.ToLowerInvariant(),reader.GetString(1));
                Assert.Equal(id,reader.GetGuid(2));
                Assert.False(reader.GetBoolean(3));
                Assert.False(await reader.ReadAsync());
            }
            // Expired correlation yields retry/unknown, not success; cannot affect another tenant.
            await Execute($"UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days' WHERE id='{id}'");
            Assert.Equal((byte)2,await Send(Report(token.Value,recipient:second)));
            Assert.Equal((0,1),await Counts());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach(var role in roles)
                await Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
            dir.Delete(recursive:true);
        }
    }

    private static async Task<byte[]> CaptureNativePostfixDsnAsync(string directory,Guid token)
    {
        var container=Environment.GetEnvironmentVariable("POSTFIX_NATIVE_CONTAINER")
            ?? throw new InvalidOperationException("Native lab container required.");
        var cert=Environment.GetEnvironmentVariable("POSTFIX_NATIVE_CERT")
            ?? throw new InvalidOperationException("Native lab certificate required.");
        // Capture existing isolated single queue only. Token is from the database, never from DSN.
        await RunNativeCaptureAsync("capture-deferred.py",container,cert,directory,token.ToString("N"));
        var fields=File.ReadAllLines(Path.Combine(directory,"identity.txt"));
        Assert.Equal(3,fields.Length);
        Assert.Equal(token.ToString("N"),fields[2]);
        var identity=new PostfixRecordIdentity("isolated-postfix-lab",fields[0],Guid.Parse(fields[1]));
        var evidence=new PostfixSnapshotEvidence("feedback@lab.test").Derive(identity,
            File.ReadAllBytes(Path.Combine(directory,"envelope.txt")),identity,PostfixOutcomeLog.Defer,
            File.ReadAllBytes(Path.Combine(directory,"defer.txt")));
        Assert.NotNull(evidence);
        Assert.Equal(token,evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient("first@lab.test",DsnAction.Delayed,"4.2.0"),Assert.Single(evidence.Outcomes));
        // Persist the original exact binding before advancing the isolated queue.
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var ledgerDirectory=Path.Combine(directory,"generation");
        Directory.CreateDirectory(ledgerDirectory);
        File.SetUnixFileMode(ledgerDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var envelope=File.ReadAllBytes(Path.Combine(directory,"envelope.txt"));
        var deferred=File.ReadAllBytes(Path.Combine(directory,"defer.txt"));
        using(var ledger=new PostfixGenerationLedger(ledgerDirectory,"feedback@lab.test"))
        {
            Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
            Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Defer,deferred));
        }
        await RunNativeCaptureAsync("capture-hard-bounce.py",container,directory);
        using(var ledger=new PostfixGenerationLedger(ledgerDirectory,"feedback@lab.test"))
        {
            var retained=ledger.ReadOriginal(identity,token);
            Assert.NotNull(retained);
            try
            {
                Assert.Equal(envelope,retained);
                Assert.True(ledger.Matches(identity,token,File.ReadAllBytes(Path.Combine(directory,"envelope.txt"))));
                var retainedOutcome=ledger.ReadOutcome(identity,token,PostfixOutcomeLog.Defer);
                Assert.NotNull(retainedOutcome);
                try
                {
                    Assert.Equal(deferred,retainedOutcome);
                    var restored=new PostfixSnapshotEvidence("feedback@lab.test").Derive(identity,retained,
                        identity,PostfixOutcomeLog.Defer,retainedOutcome);
                    Assert.NotNull(restored);
                    Assert.Equal(token,restored.FeedbackToken);
                    Assert.Equal(evidence.Outcomes,restored.Outcomes);
                }
                finally { CryptographicOperations.ZeroMemory(retainedOutcome); }
            }
            finally { CryptographicOperations.ZeroMemory(retained); }
        }
        return File.ReadAllBytes(Path.Combine(directory,"hard-dsn.eml"));
    }

    private static async Task<(byte[] Wire,RelayOutcomeEvidence Evidence)> CaptureNativeMixedPostfixDsnAsync(string directory,Guid token)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var container=Environment.GetEnvironmentVariable("POSTFIX_NATIVE_CONTAINER")
            ?? throw new InvalidOperationException("Native lab container required.");
        var cert=Environment.GetEnvironmentVariable("POSTFIX_NATIVE_CERT")
            ?? throw new InvalidOperationException("Native lab certificate required.");
        await RunNativeCaptureAsync("capture-native-bounce.py",container,cert,directory,token.ToString("N"));
        var fields=File.ReadAllLines(Path.Combine(directory,"identity.txt"));
        Assert.Equal(3,fields.Length);
        Assert.Equal(token.ToString("N"),fields[2]);
        var identity=new PostfixRecordIdentity("isolated-mixed-postfix-lab",fields[0],Guid.Parse(fields[1]));
        var envelope=File.ReadAllBytes(Path.Combine(directory,"envelope.txt"));
        var outcome=File.ReadAllBytes(Path.Combine(directory,"bounce.txt"));
        var ledgerDirectory=Path.Combine(directory,"generation");
        Directory.CreateDirectory(ledgerDirectory);
        File.SetUnixFileMode(ledgerDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        try
        {
            using(var ledger=new PostfixGenerationLedger(ledgerDirectory,"feedback@lab.test"))
            {
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.Register(identity,token,envelope));
                Assert.Equal(PostfixGenerationRegistration.Stored,ledger.RegisterOutcome(identity,token,identity,PostfixOutcomeLog.Bounce,outcome));
            }
            await RunNativeCaptureAsync("complete-native-bounce.py",container,directory);
            using var reopened=new PostfixGenerationLedger(ledgerDirectory,"feedback@lab.test");
            var retainedEnvelope=reopened.ReadOriginal(identity,token);
            var retainedOutcome=reopened.ReadOutcome(identity,token,PostfixOutcomeLog.Bounce);
            try
            {
                Assert.Equal(envelope,retainedEnvelope);
                Assert.Equal(outcome,retainedOutcome);
                var evidence=new PostfixSnapshotEvidence("feedback@lab.test").Derive(identity,retainedEnvelope!,
                    identity,PostfixOutcomeLog.Bounce,retainedOutcome!);
                Assert.NotNull(evidence);
                Assert.Equal(token,evidence.FeedbackToken);
                Assert.Equal(new DsnRecipient("first@lab.test",DsnAction.Failed,"5.1.1"),Assert.Single(evidence.Outcomes));
                var wire=File.ReadAllBytes(Path.Combine(directory,"hard-dsn.eml"));
                var machine=new DsnMimeExtractor().ExtractMachineReport(wire);
                Assert.NotNull(machine);
                var report=new DeliveryStatusReportParser().Parse(machine);
                Assert.NotNull(report);
                Assert.Equal(token.ToString("N"),report.OriginalEnvelopeId);
                Assert.Equal(Assert.Single(evidence.Outcomes),Assert.Single(report.Recipients));
                return (wire,evidence);
            }
            finally
            {
                if(retainedEnvelope is not null) CryptographicOperations.ZeroMemory(retainedEnvelope);
                if(retainedOutcome is not null) CryptographicOperations.ZeroMemory(retainedOutcome);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelope);
            CryptographicOperations.ZeroMemory(outcome);
        }
    }

    private static async Task RunNativeCaptureAsync(string script,params string[] args)
    {
        var scripts=Environment.GetEnvironmentVariable("POSTFIX_NATIVE_SCRIPTS")
        ?? throw new InvalidOperationException("Native lab scripts required.");
        var start=new ProcessStartInfo("python3"){UseShellExecute=false};
        start.ArgumentList.Add(Path.Combine(scripts,script));
        foreach(var arg in args) start.ArgumentList.Add(arg);
        using var process=Process.Start(start) ?? throw new InvalidOperationException("Lab capture process failed to start.");
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
            Assert.Equal(0,process.ExitCode);
        }
        finally
        {
            if(!process.HasExited) process.Kill(entireProcessTree:true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task DeliverCapturedDsnAsync(string socket,byte[] key,RelayOutcomeEvidence evidence,byte[] wire)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux collector required.");
        var executable=Environment.GetEnvironmentVariable("POSTFIX_COLLECTOR_EXE")
            ?? throw new InvalidOperationException("Built collector executable required.");
        Assert.True(Path.IsPathFullyQualified(executable));
        var root=Directory.CreateTempSubdirectory("rystem-dsn-db-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var secrets=root.CreateSubdirectory("keys").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            File.SetUnixFileMode(spool,mode);
            File.SetUnixFileMode(secrets,mode);
            var keyPath=Path.Combine(secrets,"key");
            await File.WriteAllBytesAsync(keyPath,key);
            File.SetUnixFileMode(keyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using(var pipeline=new DsnCollectorPipeline("synthetic",key,"feedback@lab.test",spool,socket,TimeProvider.System))
            {
                Assert.Equal(DsnSpoolEnqueueResult.Rejected,await pipeline.StageVerifiedAsync(
                    evidence with {FeedbackToken=Guid.NewGuid()},wire,timeout.Token));
                Assert.Equal(DsnSpoolEnqueueResult.Stored,await pipeline.StageVerifiedAsync(
                    evidence,wire,timeout.Token));
                Assert.Single(Directory.GetFiles(spool,"*.pending"));
            }
            var start=new ProcessStartInfo(executable){UseShellExecute=false};
            foreach(var arg in new[]{"synthetic","feedback@lab.test",spool,socket,keyPath,"1"}) start.ArgumentList.Add(arg);
            using var process=Process.Start(start) ?? throw new InvalidOperationException("Collector process failed to start.");
            try
            {
                while(Directory.GetFiles(spool,"*.pending").Length!=0)
                {
                    Assert.False(process.HasExited);
                    await Task.Delay(TimeSpan.FromMilliseconds(20),timeout.Token);
                }
                Assert.False(process.HasExited);
                Assert.Empty(Directory.GetFiles(spool,"*.quarantine"));
            }
            finally
            {
                if(!process.HasExited) process.Kill(entireProcessTree:true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally { root.Delete(recursive:true); }
    }

    private const string TenantInitial = "tenant-initial-secret-123";
    private const string TenantReplacement = "tenant-replacement-password-123";

    private static async Task<HttpResponseMessage> CreateOrganization(HttpClient client, string name, string password, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/organizations")
        { Content = JsonContent.Create(new { name, username = "admin", initialPassword = password }) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> TenantLogin(HttpClient client, Guid tenantId, string password) =>
        await Post(client, "login", new { tenantId, username = "admin", password }, await Csrf(client));

    private static async Task SignInWithCode(HttpClient client, Guid? tenantId, string password, string code)
    {
        using var response = await Post(client, "login", new { tenantId, username = "admin", password, code }, await Csrf(client));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task CompleteFirstAccess(HttpClient client, string initial, string replacement)
    {
        using var change = await Post(client, "password", new { oldPassword = initial, newPassword = replacement }, await Csrf(client));
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
    }

    private async Task<Guid> Provision(HttpClient platform, string name = "Example organization")
    {
        using var response = await CreateOrganization(platform, name, TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.TryGetProperty("passwordHash", out _));
        Assert.False(body.TryGetProperty("initialPassword", out _));
        return body.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Provisioning_requires_platform_access_password_change_and_csrf()
    {
        using var platform = Client();
        using var anonymous = await CreateOrganization(platform, "Example", TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var login = await Login(platform, Initial);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var before = await CreateOrganization(platform, "Example", TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        using var missing = await CreateOrganization(platform, "Example", TenantInitial, null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var invalid = await CreateOrganization(platform, "Example", "admin", await Csrf(platform));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var invalidName = await CreateOrganization(platform, "   ", TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.BadRequest, invalidName.StatusCode);
        Assert.NotEqual(Guid.Empty, await Provision(platform));
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM tenants", db);
        Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Tenant_login_is_explicit_and_current_organization_cannot_be_overridden()
    {
        using var platform = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        var firstId = await Provision(platform, "First organization");
        var secondId = await Provision(platform, "Second organization");
        using var tenant = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(tenant, firstId, Replacement)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, firstId, TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.GetAsync("/api/admin/organizations/current")).StatusCode);
        await CompleteFirstAccess(tenant, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, firstId, TenantReplacement)).StatusCode);
        tenant.DefaultRequestHeaders.Add("X-Tenant-Id", secondId.ToString());
        var current = await tenant.GetFromJsonAsync<JsonElement>("/api/admin/organizations/current?tenantId=" + secondId);
        Assert.Equal(firstId, current.GetProperty("id").GetGuid());
        Assert.Equal("First organization", current.GetProperty("name").GetString());
        using var unauthorized = await CreateOrganization(tenant, "Forbidden", TenantInitial, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        using var other = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(other, secondId, TenantReplacement)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(other, secondId, TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(other, Guid.NewGuid(), TenantInitial)).StatusCode);
    }

    [Fact]
    public async Task Provisioning_persists_first_administrator_and_audit_in_one_transaction()
    {
        using var platform = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        using var login = await Login(platform, Replacement);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var actor = await login.Content.ReadFromJsonAsync<JsonElement>();
        var id = await Provision(platform);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT a.username, a.must_change_password, a.is_bootstrap, a.password_hash,
                e.actor_tenant_id, e.actor_administrator_id, e.action
            FROM administrators a JOIN organization_audit e ON e.tenant_id = a.tenant_id
            WHERE a.tenant_id = @id
            """, db);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("admin", reader.GetString(0));
        Assert.True(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.NotEqual(TenantInitial, reader.GetString(3));
        Assert.Equal(actor.GetProperty("tenantId").GetGuid(), reader.GetGuid(4));
        Assert.Equal(actor.GetProperty("id").GetGuid(), reader.GetGuid(5));
        Assert.Equal("organization.created", reader.GetString(6));
        Assert.False(await reader.ReadAsync());
    }

    private const string MemberInitial = "member-initial-secret-123";
    private const string MemberReplacement = "member-replacement-secret-123";
    private const string MembersPath = "/api/admin/organizations/current/administrators";

    private async Task<Guid> ReadyTenant(HttpClient platform, HttpClient tenant)
    {
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        var id = await Provision(platform);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, id, TenantInitial)).StatusCode);
        await CompleteFirstAccess(tenant, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, id, TenantReplacement)).StatusCode);
        return id;
    }

    private static async Task<HttpResponseMessage> MemberPost(HttpClient client, string path, object payload, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, MembersPath + path)
            { Content = JsonContent.Create(payload) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    private static async Task<Guid> AddMember(HttpClient client, string username = "second")
    {
        using var response = await MemberPost(client, "", new { username, initialPassword = MemberInitial }, await Csrf(client));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var state = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(state.TryGetProperty("passwordHash", out _));
        Assert.False(state.TryGetProperty("initialPassword", out _));
        Assert.True(state.GetProperty("enabled").GetBoolean());
        Assert.True(state.GetProperty("mustChangePassword").GetBoolean());
        return state.GetProperty("id").GetGuid();
    }

    private static async Task<HttpResponseMessage> SetMemberEnabled(HttpClient client, Guid id, bool enabled) =>
        await MemberPost(client, "/" + id + "/enabled", new { enabled }, await Csrf(client));

    private static async Task<HttpResponseMessage> MemberLogin(HttpClient client, Guid tenantId, string password) =>
        await Post(client, "login", new { tenantId, username = "second", password }, await Csrf(client));

    private static async Task<Guid> CurrentAdminId(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("id").GetGuid();

    [Fact]
    public async Task Membership_requires_authentication_csrf_and_unique_username()
    {
        using var platform = Client();
        using var tenant = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await tenant.GetAsync(MembersPath)).StatusCode);
        var tenantId = await ReadyTenant(platform, tenant);
        using var missing = await MemberPost(tenant, "", new { username = "second", initialPassword = MemberInitial }, null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var invalid = await MemberPost(tenant, "", new { username = "invalid user", initialPassword = MemberInitial }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var weak = await MemberPost(tenant, "", new { username = "second", initialPassword = "admin" }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        var memberId = await AddMember(tenant);
        using var duplicate = await MemberPost(tenant, "", new { username = "second", initialPassword = MemberInitial }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var list = await tenant.GetFromJsonAsync<JsonElement>(MembersPath);
        Assert.Equal(2, list.GetArrayLength());
        Assert.Contains(list.EnumerateArray(), x => x.GetProperty("id").GetGuid() == memberId);
        Assert.All(list.EnumerateArray(), x => Assert.False(x.TryGetProperty("passwordHash", out _)));
        using var member = Client();
        Assert.Equal(HttpStatusCode.OK, (await MemberLogin(member, tenantId, MemberInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(MembersPath)).StatusCode);
    }

    [Fact]
    public async Task Disable_revokes_sessions_and_reenable_does_not_restore_them()
    {
        using var platform = Client();
        using var tenant = Client();
        var tenantId = await ReadyTenant(platform, tenant);
        var owner = await CurrentAdminId(tenant);
        Assert.Equal(HttpStatusCode.Conflict, (await SetMemberEnabled(tenant, owner, false)).StatusCode);
        var memberId = await AddMember(tenant);
        using var member = Client();
        Assert.Equal(HttpStatusCode.OK, (await MemberLogin(member, tenantId, MemberInitial)).StatusCode);
        await CompleteFirstAccess(member, MemberInitial, MemberReplacement);
        Assert.Equal(HttpStatusCode.OK, (await MemberLogin(member, tenantId, MemberReplacement)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SetMemberEnabled(tenant, memberId, false)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/admin/auth/me")).StatusCode);
        using var fresh = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await MemberLogin(fresh, tenantId, MemberReplacement)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SetMemberEnabled(tenant, memberId, true)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await member.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await MemberLogin(fresh, tenantId, MemberReplacement)).StatusCode);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT action FROM administrator_audit
            WHERE tenant_id = @tenant AND target_administrator_id = @target AND actor_administrator_id = @actor
            ORDER BY action
            """, db);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("target", memberId);
        command.Parameters.AddWithValue("actor", owner);
        await using var reader = await command.ExecuteReaderAsync();
        var actions = new List<string>();
        while (await reader.ReadAsync()) actions.Add(reader.GetString(0));
        Assert.Equal(new[] { "administrator.created", "administrator.disabled", "administrator.enabled" }, actions);
    }

    [Fact]
    public async Task Membership_cannot_cross_tenants_or_disable_platform_bootstrap()
    {
        using var platform = Client();
        using var tenant = Client();
        var tenantId = await ReadyTenant(platform, tenant);
        var secondId = await Provision(platform, "Other");
        using var other = Client();
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(other, secondId, TenantInitial)).StatusCode);
        await CompleteFirstAccess(other, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(other, secondId, TenantReplacement)).StatusCode);
        var foreignId = await CurrentAdminId(other);
        tenant.DefaultRequestHeaders.Add("X-Tenant-Id", secondId.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await SetMemberEnabled(tenant, foreignId, false)).StatusCode);
        var list = await tenant.GetFromJsonAsync<JsonElement>(MembersPath + "?tenantId=" + secondId);
        Assert.Single(list.EnumerateArray());
        Assert.Equal(tenantId, list[0].GetProperty("tenantId").GetGuid());
        var bootstrapId = await CurrentAdminId(platform);
        Assert.Equal(HttpStatusCode.Conflict, (await SetMemberEnabled(platform, bootstrapId, false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/admin/profile")).StatusCode);
    }

    [Fact]
    public async Task Concurrent_self_disable_keeps_one_active_administrator()
    {
        using var platform = Client();
        using var tenant = Client();
        var tenantId = await ReadyTenant(platform, tenant);
        var ownerId = await CurrentAdminId(tenant);
        var memberId = await AddMember(tenant);
        using var member = Client();
        Assert.Equal(HttpStatusCode.OK, (await MemberLogin(member, tenantId, MemberInitial)).StatusCode);
        await CompleteFirstAccess(member, MemberInitial, MemberReplacement);
        Assert.Equal(HttpStatusCode.OK, (await MemberLogin(member, tenantId, MemberReplacement)).StatusCode);
        var results = await Task.WhenAll(SetMemberEnabled(tenant, ownerId, false), SetMemberEnabled(member, memberId, false));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM administrators WHERE tenant_id = @tenant AND enabled", db);
        command.Parameters.AddWithValue("tenant", tenantId);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Non_owner_role_enforces_tenant_scope_and_http_membership_uses_it()
    {
        using var platform = Client();
        using var tenant = Client();
        var firstId = await ReadyTenant(platform, tenant);
        var secondId = await Provision(platform, "Other tenant");
        var role = "runtime_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using var owner = new NpgsqlConnection(ScopedConnection);
        await owner.OpenAsync();
        try
        {
            await using (var setup = new NpgsqlCommand($"""
                CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {schema} TO {role};
                GRANT SELECT, UPDATE(name) ON tenants TO {role};
                GRANT SELECT, INSERT, UPDATE(enabled, version, password_hash, must_change_password) ON administrators TO {role};
                GRANT SELECT, DELETE ON admin_sessions TO {role};
                GRANT SELECT, INSERT ON administrator_audit TO {role};
                GRANT SELECT ON organization_audit TO {role};
                GRANT EXECUTE ON FUNCTION rystem_dns_reserve_manual() TO {role};
                GRANT EXECUTE ON FUNCTION rystem_mail_admin_mailbox(uuid,uuid) TO {role};
                GRANT EXECUTE ON FUNCTION rystem_mail_notice_prepare(uuid,uuid,uuid), rystem_mail_notice_deliver(uuid,uuid,uuid,bigint,text,bytea,jsonb) TO {role};
                GRANT EXECUTE ON FUNCTION rystem_transport_return_path(uuid,uuid,bigint) TO {role};
                GRANT EXECUTE ON FUNCTION rystem_unsubscribe_list(uuid,uuid,bigint,text,text,integer), rystem_unsubscribe_remove(uuid,uuid,bigint,text,text) TO {role};
                GRANT EXECUTE ON FUNCTION rystem_webhook_list(uuid,uuid,bigint), rystem_webhook_create(uuid,uuid,bigint,uuid,text,text[],boolean,uuid,text,bytea), rystem_webhook_update(uuid,uuid,bigint,uuid,text,text[],boolean,bigint), rystem_webhook_set_enabled(uuid,uuid,bigint,uuid,boolean,bigint), rystem_webhook_delete(uuid,uuid,bigint,uuid,bigint), rystem_webhook_test(uuid,uuid,bigint,uuid,uuid), rystem_webhook_rotate(uuid,uuid,bigint,uuid,uuid,text,bytea,integer,bigint), rystem_webhook_deliveries(uuid,uuid,bigint,uuid,text,uuid,integer), rystem_webhook_redeliver(uuid,uuid,bigint,uuid,uuid), rystem_webhook_replay(uuid,uuid,bigint,uuid,timestamptz,timestamptz,text[],uuid), rystem_admin_attachment_policy(uuid,uuid,bigint), rystem_admin_attachment_policy_save(uuid,uuid,bigint,bigint,text,integer,bigint,bigint) TO {role};
                GRANT EXECUTE ON FUNCTION rystem_readiness(uuid,uuid,bigint) TO {role};
                GRANT EXECUTE ON FUNCTION rystem_transport_read(uuid,uuid,bigint), rystem_transport_save(uuid,uuid,bigint,smallint,text,integer,smallint,text,bytea,text,smallint,integer,bigint), rystem_transport_secret(uuid,uuid,bigint), rystem_transport_selection(uuid), rystem_transport_test_reserve(uuid,uuid,bigint), rystem_transport_direct_dns(uuid,uuid,bigint), rystem_transport_readiness(uuid,uuid,bigint), rystem_transport_readiness_save(uuid,uuid,bigint,uuid,text[]), rystem_admin_message_list(uuid,uuid,bigint,uuid,text,uuid,timestamptz,timestamptz,uuid,integer,uuid), rystem_admin_test_sender(uuid,uuid,bigint,uuid), rystem_admin_message_events(uuid,uuid,bigint,uuid), rystem_admin_outbox_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text), rystem_admin_outbox_test_replay(uuid,uuid,bigint,text,bytea), rystem_admin_content_refused(uuid,uuid,bigint), rystem_admin_content_precheck(uuid,uuid,bigint,uuid,integer), rystem_admin_outbox_template_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text,text,uuid,integer,bigint,bytea), rystem_admin_sending_view(uuid,uuid,bigint) TO {role};
                CREATE FUNCTION check_runtime_insert() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF current_user <> '{role}' THEN RAISE EXCEPTION 'membership insert did not use tenant role'; END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER check_runtime_insert BEFORE INSERT ON administrators
                FOR EACH ROW WHEN (NEW.username = 'second') EXECUTE FUNCTION check_runtime_insert();
                """, owner))
                await setup.ExecuteNonQueryAsync();

            var runtimeConnection = new NpgsqlConnectionStringBuilder(ScopedConnection)
            {
                Username = role, Password = password, MaxPoolSize = 1
            }.ConnectionString;
            await using (var source = NpgsqlDataSource.Create(runtimeConnection))
            {
                await using (var db = await source.OpenConnectionAsync())
                {
                    await using var missing = new NpgsqlCommand("SELECT count(*) FROM administrators", db);
                    Assert.Equal(0L, (long)(await missing.ExecuteScalarAsync())!);
                    await using var tx = await db.BeginTransactionAsync();
                    await using var context = new NpgsqlCommand("SELECT set_config('rystem.tenant_id', @tenant, true)", db, tx);
                    context.Parameters.AddWithValue("tenant", firstId.ToString());
                    await context.ExecuteNonQueryAsync();
                    await using var count = new NpgsqlCommand("SELECT count(*) FROM administrators", db, tx);
                    Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
                    await using var cross = new NpgsqlCommand("UPDATE administrators SET enabled = false WHERE tenant_id = @tenant", db, tx);
                    cross.Parameters.AddWithValue("tenant", secondId);
                    Assert.Equal(0, await cross.ExecuteNonQueryAsync());
                    await using var foreign = new NpgsqlCommand("SELECT count(*) FROM tenants WHERE id = @tenant", db, tx);
                    foreign.Parameters.AddWithValue("tenant", secondId);
                    Assert.Equal(0L, (long)(await foreign.ExecuteScalarAsync())!);
                    await tx.CommitAsync();
                    await using var reset = new NpgsqlCommand("SELECT count(*) FROM administrators", db);
                    Assert.Equal(0L, (long)(await reset.ExecuteScalarAsync())!);
                }
                await using var reused = await source.OpenConnectionAsync();
                await using var reusedCount = new NpgsqlCommand("SELECT count(*) FROM tenants", reused);
                Assert.Equal(0L, (long)(await reusedCount.ExecuteScalarAsync())!);
            }

            await using var scopedHost = MakeFactory(null).WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:PostgresTenant"] = runtimeConnection
                })));
            using var scopedClient = Client(scopedHost);
            Assert.Equal(HttpStatusCode.OK, (await TenantLogin(scopedClient, firstId, TenantReplacement)).StatusCode);
            var memberId = await AddMember(scopedClient);
            var list = await scopedClient.GetFromJsonAsync<JsonElement>(MembersPath);
            Assert.Equal(2, list.GetArrayLength());
            Assert.All(list.EnumerateArray(), item => Assert.Equal(firstId, item.GetProperty("tenantId").GetGuid()));
            Assert.Equal(HttpStatusCode.NoContent, (await SetMemberEnabled(scopedClient, memberId, false)).StatusCode);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"""
                DROP TRIGGER IF EXISTS check_runtime_insert ON administrators;
                DROP FUNCTION IF EXISTS check_runtime_insert();
                DROP OWNED BY {role};
                DROP ROLE {role};
                """, owner);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Configured_tenant_connection_rejects_table_owner()
    {
        await using var invalid = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PostgresTenant"] = ScopedConnection
            })));
        Assert.ThrowsAny<Exception>(() => invalid.CreateClient());
    }

    [Fact]
    public async Task Production_requires_separate_runtime_roles_and_no_owner_credentials()
    {
        await using var invalid = MakeFactory(Initial).WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        Assert.ThrowsAny<Exception>(() => invalid.CreateClient());
    }

    [Fact]
    public async Task Production_runtime_executes_authentication_and_provisioning_without_table_grants()
    {
        // Initialize using the owner outside the serving host.
        await using (var source = NpgsqlDataSource.Create(ScopedConnection))
        {
            var store = new Rystem.CommunicationServices.Infrastructures.Administration.PostgresAdministratorStore(source);
            await store.MigrateAsync();
            await new Rystem.CommunicationServices.Business.Administration.AdministratorService(store,
                new Rystem.CommunicationServices.Infrastructures.Administration.IdentityPasswordHasher()).BootstrapAsync(Initial, false);
        }
        var runtime = "auth_" + Guid.NewGuid().ToString("N");
        var scoped = "tenant_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using var owner = new NpgsqlConnection(ScopedConnection);
        await owner.OpenAsync();
        try
        {
            await using (var setup = new NpgsqlCommand($"""
                CREATE ROLE {runtime} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                CREATE ROLE {scoped} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {schema} TO {runtime}, {scoped};
                GRANT EXECUTE ON FUNCTION rystem_schema_version(), rystem_find_bootstrap(), rystem_find_username(uuid, text), rystem_find_administrator(uuid, uuid), rystem_replace_password(uuid, uuid, bigint, text), rystem_reserve_attempt(text), rystem_create_session(bytea, uuid, uuid, bigint, boolean), rystem_find_session(bytea), rystem_revoke_session(bytea), rystem_provision(uuid, uuid, bigint, uuid, uuid, text, text, text), rystem_list_organizations(uuid, uuid, bigint, uuid, integer), rystem_set_organization_active(uuid, uuid, bigint, uuid, boolean), rystem_find_device(uuid, uuid, bytea[]), rystem_remember_device(bytea, uuid, uuid, bigint, bytea), rystem_reset_password(uuid, uuid, bigint, uuid, text) TO {runtime};
                GRANT EXECUTE ON FUNCTION rystem_entra_accounts(uuid, uuid), rystem_platform_marketplace_overview(uuid, uuid, bigint) TO {runtime};
                GRANT EXECUTE ON FUNCTION rystem_platform_sending_overview(uuid, uuid, bigint), rystem_platform_sending_settings_save(uuid, uuid, bigint, bigint, jsonb), rystem_platform_sending_limits_save(uuid, uuid, bigint, uuid, bigint, boolean, integer, integer), rystem_platform_sending_pause(uuid, uuid, bigint, uuid, bigint, text), rystem_platform_sending_release(uuid, uuid, bigint, uuid, bigint, text), rystem_platform_feedback_read(uuid, uuid, bigint), rystem_platform_feedback_save(uuid, uuid, bigint, bigint, text[], text[]) TO {runtime};
                GRANT EXECUTE ON FUNCTION rystem_mfa_read(uuid, uuid), rystem_mfa_start(uuid, uuid, bigint, bytea), rystem_mfa_confirm(uuid, uuid, bigint, bytea, bigint, bytea[]), rystem_mfa_use_step(uuid, uuid, bytea, bigint), rystem_mfa_use_recovery(uuid, uuid, bytea), rystem_mfa_failed(uuid, uuid), rystem_mfa_recovery_codes(uuid, uuid, bigint, bytea[]) TO {runtime};
                GRANT EXECUTE ON FUNCTION rystem_platform_transport_policy_read(uuid,uuid,bigint,uuid), rystem_platform_transport_policy_save(uuid,uuid,bigint,uuid,boolean,boolean,boolean,bigint), rystem_platform_relay_read(uuid,uuid,bigint), rystem_platform_relay_save(uuid,uuid,bigint,text,integer,smallint,text,bytea,text,smallint,bigint), rystem_platform_relay_secret(uuid,uuid,bigint), rystem_platform_relay_test_reserve(uuid,uuid,bigint) TO {runtime};
                GRANT EXECUTE ON FUNCTION rystem_platform_dns_grant_list(uuid,uuid,bigint), rystem_platform_dns_grant_create(uuid,uuid,bigint,uuid,uuid,text,text), rystem_platform_dns_grant_revoke(uuid,uuid,bigint,uuid) TO {runtime};
                GRANT EXECUTE ON FUNCTION rystem_platform_direct_read(uuid,uuid,bigint), rystem_platform_direct_settings_save(uuid,uuid,bigint,bigint,text,text,text,text[],text[],integer,integer,integer,integer,integer,integer[]), rystem_platform_direct_enable(uuid,uuid,bigint,bigint,boolean), rystem_platform_direct_address_save(uuid,uuid,bigint,uuid,text,text,text,boolean,boolean,boolean,boolean,bigint), rystem_platform_direct_preflight_request(uuid,uuid,bigint), rystem_platform_direct_pause(uuid,uuid,bigint,uuid,boolean), rystem_platform_unsubscribe_read(uuid,uuid,bigint), rystem_platform_unsubscribe_save(uuid,uuid,bigint,text) TO {runtime};
                GRANT SELECT, UPDATE(name) ON tenants TO {scoped};
                GRANT SELECT, INSERT, UPDATE(enabled, version) ON administrators TO {scoped};
                GRANT SELECT, DELETE ON admin_sessions TO {scoped};
                GRANT SELECT, INSERT ON administrator_audit TO {scoped};
                GRANT SELECT, INSERT ON organization_audit TO {scoped};
                GRANT SELECT, INSERT, UPDATE(claimed, verified_until, verification_version, enabled, retired, next_check_at, lease_id, lease_until) ON email_domains TO {scoped};
                GRANT SELECT, INSERT ON email_domain_audit TO {scoped};
                GRANT SELECT, INSERT, UPDATE(started_at, attempts) ON email_domain_query_windows TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_dns_reserve_manual() TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_mail_admin_mailbox(uuid,uuid) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_mail_notice_prepare(uuid,uuid,uuid), rystem_mail_notice_deliver(uuid,uuid,uuid,bigint,text,bytea,jsonb) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_transport_return_path(uuid,uuid,bigint) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_unsubscribe_list(uuid,uuid,bigint,text,text,integer), rystem_unsubscribe_remove(uuid,uuid,bigint,text,text) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_webhook_list(uuid,uuid,bigint), rystem_webhook_create(uuid,uuid,bigint,uuid,text,text[],boolean,uuid,text,bytea), rystem_webhook_update(uuid,uuid,bigint,uuid,text,text[],boolean,bigint), rystem_webhook_set_enabled(uuid,uuid,bigint,uuid,boolean,bigint), rystem_webhook_delete(uuid,uuid,bigint,uuid,bigint), rystem_webhook_test(uuid,uuid,bigint,uuid,uuid), rystem_webhook_rotate(uuid,uuid,bigint,uuid,uuid,text,bytea,integer,bigint), rystem_webhook_deliveries(uuid,uuid,bigint,uuid,text,uuid,integer), rystem_webhook_redeliver(uuid,uuid,bigint,uuid,uuid), rystem_webhook_replay(uuid,uuid,bigint,uuid,timestamptz,timestamptz,text[],uuid), rystem_admin_attachment_policy(uuid,uuid,bigint), rystem_admin_attachment_policy_save(uuid,uuid,bigint,bigint,text,integer,bigint,bigint) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_readiness(uuid,uuid,bigint) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_transport_read(uuid,uuid,bigint), rystem_transport_save(uuid,uuid,bigint,smallint,text,integer,smallint,text,bytea,text,smallint,integer,bigint), rystem_transport_secret(uuid,uuid,bigint), rystem_transport_selection(uuid), rystem_transport_test_reserve(uuid,uuid,bigint), rystem_transport_direct_dns(uuid,uuid,bigint), rystem_transport_readiness(uuid,uuid,bigint), rystem_transport_readiness_save(uuid,uuid,bigint,uuid,text[]), rystem_admin_message_list(uuid,uuid,bigint,uuid,text,uuid,timestamptz,timestamptz,uuid,integer,uuid), rystem_admin_test_sender(uuid,uuid,bigint,uuid), rystem_admin_message_events(uuid,uuid,bigint,uuid), rystem_admin_outbox_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text), rystem_admin_outbox_test_replay(uuid,uuid,bigint,text,bytea), rystem_admin_content_refused(uuid,uuid,bigint), rystem_admin_content_precheck(uuid,uuid,bigint,uuid,integer), rystem_admin_outbox_template_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text,text,uuid,integer,bigint,bytea), rystem_admin_sending_view(uuid,uuid,bigint) TO {scoped};
                GRANT SELECT(tenant_id,domain_id,id,public_key,created_at,publication_version,publication_verified_until,publication_domain_version,lifecycle_state), INSERT(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope), UPDATE(publication_version,publication_verified_until,publication_domain_version,lifecycle_state) ON email_dkim_keys TO {scoped};
                GRANT SELECT, INSERT ON email_dkim_audit TO {scoped};
                GRANT SELECT, INSERT(tenant_id,id,domain_id,address,display_name), UPDATE(enabled,version,display_name,profile_version) ON email_senders TO {scoped};
                GRANT SELECT, INSERT ON email_sender_audit TO {scoped};
                GRANT SELECT, INSERT(tenant_id,id,name,service_id), UPDATE(enabled,version) ON email_sender_groups TO {scoped};
                GRANT SELECT, INSERT(tenant_id,id,name), UPDATE(name,archived_at,version) ON organization_services TO {scoped};
                GRANT SELECT, INSERT, DELETE ON email_sender_group_members TO {scoped};
                GRANT SELECT, INSERT ON email_sender_group_audit TO {scoped};
                GRANT SELECT(tenant_id,id,name,created_at,expires_at,revoked_at,replaced_by,service_id) ON email_api_keys TO {scoped};
                GRANT SELECT ON email_api_key_grants,email_api_key_audit TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[]),
                    rystem_api_key_revoke(uuid,uuid,bigint,uuid),rystem_api_key_rotate(uuid,uuid,bigint,uuid,uuid,bytea,integer) TO {scoped};
                GRANT EXECUTE ON FUNCTION rystem_api_key_suppression_add(uuid,uuid,bigint,text),
                    rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer),
                    rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text),
                    rystem_api_key_bounce_hold_status(uuid,uuid,bigint),
                    rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid) TO {scoped};
                GRANT SELECT, INSERT, UPDATE(started_at,attempts) ON email_dkim_creation_windows TO {scoped};
                """, owner))
                await setup.ExecuteNonQueryAsync();

            string RoleConnection(string role) => new NpgsqlConnectionStringBuilder(ScopedConnection)
                { Username = role, Password = password }.ConnectionString;

            await using (var db = new NpgsqlConnection(RoleConnection(runtime)))
            {
                await db.OpenAsync();
                await using var direct = new NpgsqlCommand("SELECT password_hash FROM administrators", db);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteScalarAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
                await using var budget = new NpgsqlCommand("SELECT rystem_dns_reserve_manual()", db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => budget.ExecuteScalarAsync())).SqlState);
            }
            await using (var db = new NpgsqlConnection(RoleConnection(scoped)))
            {
                await db.OpenAsync();
                await using var call = new NpgsqlCommand("SELECT * FROM rystem_find_bootstrap()", db);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => call.ExecuteScalarAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
                await using var budget = new NpgsqlCommand("SELECT * FROM email_dns_global_budget", db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => budget.ExecuteScalarAsync())).SqlState);
                await using var internalCall = new NpgsqlCommand("SELECT rystem_dns_reserve_budget(false)", db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => internalCall.ExecuteScalarAsync())).SqlState);
                await using var workerCall = new NpgsqlCommand("SELECT * FROM rystem_dns_claim()", db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => workerCall.ExecuteScalarAsync())).SqlState);
            }
            var dns = new TestDns();
            var clock = new TestClock();
            await using var production = MakeFactory(null).WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns);
                    services.AddSingleton<TimeProvider>(clock);
                });
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    // Production keeps the default: a second factor is required.
                    ["Administration:RequireMfa"] = null,
                    ["ConnectionStrings:Postgres"] = RoleConnection(runtime),
                    ["ConnectionStrings:PostgresTenant"] = RoleConnection(scoped),
                    ["EmailDkim:Enabled"] = "true",
                    ["EmailDkim:WrappingKeyId"] = "production-test-kek",
                    ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                }));
            });
            using var platform = Client(production);
            var restoredConfiguration=production.Services.GetRequiredService<IConfiguration>();
            Assert.Equal(2,await Rystem.CommunicationServices.Applications.Administration.RestoredDatabaseVerification.ValidateAsync(
                production.Services,restoredConfiguration,CancellationToken.None));
            var conflict=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["Administration:InitializeOnly"]="true"
            }).Build();
            await Assert.ThrowsAsync<InvalidOperationException>(()=>
                Rystem.CommunicationServices.Applications.Administration.RestoredDatabaseVerification.ValidateAsync(
                    production.Services,conflict,CancellationToken.None));
            // With the marketplace on, its own restricted role is required at start and on restore (013).
            var marketplace = "market_" + Guid.NewGuid().ToString("N");
            await using (var setup = new NpgsqlCommand($"""
                CREATE ROLE {marketplace} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {schema} TO {marketplace};
                GRANT EXECUTE ON FUNCTION rystem_marketplace_event(jsonb), rystem_marketplace_confirm_claim(integer),
                    rystem_marketplace_confirm_result(text, boolean, text, integer), rystem_marketplace_status_claim(integer),
                    rystem_marketplace_status_apply(jsonb), rystem_marketplace_refused(text),
                    rystem_marketplace_hub_pause(integer),
                    rystem_marketplace_usage_claim(uuid, integer, integer, jsonb),
                    rystem_marketplace_usage_result(uuid, uuid, boolean, text, integer, jsonb),
                    rystem_marketplace_usage_read_claim(integer), rystem_marketplace_usage_read_apply(jsonb),
                    rystem_marketplace_purge()
                    TO {marketplace};
                """, owner))
                await setup.ExecuteNonQueryAsync();
            try
            {
                WebApplicationFactory<Program> Selling(string connection) => production.WithWebHostBuilder(builder =>
                    builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:PostgresMarketplace"] = connection,
                        ["Marketplace:Enabled"] = "true", ["Marketplace:HubUrl"] = "https://hub.invalid",
                        ["Marketplace:HubApiKey"] = new string('h', 32), ["Marketplace:WebhookKey"] = new string('k', 32),
                        ["Marketplace:SigningSecret"] = new string('s', 32), ["Marketplace:PortalUrl"] = "https://portal.example",
                        ["Marketplace:Entra:ClientId"] = Guid.NewGuid().ToString(),
                        ["Marketplace:Entra:ClientSecret"] = new string('c', 32)
                    })));
                await using (var privileged = Selling(ScopedConnection))
                    Assert.ThrowsAny<Exception>(() => privileged.CreateClient());
                await using var selling = Selling(RoleConnection(marketplace));
                using var buyer = Client(selling);
                Assert.Equal(3, await Rystem.CommunicationServices.Applications.Administration.RestoredDatabaseVerification.ValidateAsync(
                    selling.Services, selling.Services.GetRequiredService<IConfiguration>(), CancellationToken.None));
            }
            finally
            {
                await using var cleanup = new NpgsqlCommand($"DROP OWNED BY {marketplace}; DROP ROLE {marketplace}", owner);
                await cleanup.ExecuteNonQueryAsync();
            }
            if(Environment.GetEnvironmentVariable("RESTORE_VERIFY_APPHOST") is { } executable)
            {
                Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable));
                async Task<(int Exit,string Output,string Error)> RunVerifier(string runtimeConnection,
                    bool initialize=false,bool mixedArguments=false)
                {
                    var start=new ProcessStartInfo(executable)
                    {
                        UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true
                    };
                    start.ArgumentList.Add("--verify-restored-database");
                    if(mixedArguments) start.ArgumentList.Add("--unexpected");
                    // Remove inherited application configuration; inject only
                    // explicitly selected synthetic fixture values.
                    foreach(var name in start.Environment.Keys.ToArray())
                        if(name.StartsWith("ConnectionStrings__",StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("Administration__",StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("Email",StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("ASPNETCORE_",StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("DOTNET_",StringComparison.OrdinalIgnoreCase))
                            start.Environment.Remove(name);
                    start.Environment["DOTNET_ENVIRONMENT"]="Production";
                    start.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
                    start.Environment["ConnectionStrings__Postgres"]=runtimeConnection;
                    start.Environment["ConnectionStrings__PostgresTenant"]=RoleConnection(scoped);
                    start.Environment["Administration__InitializeOnly"]=initialize?"true":"false";
                    using var process=Process.Start(start)??throw new InvalidOperationException("Verifier process failed to start.");
                    var stdout=process.StandardOutput.ReadToEndAsync();
                    var stderr=process.StandardError.ReadToEndAsync();
                    try
                    {
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(75));
                        return (process.ExitCode,await stdout,await stderr);
                    }
                    finally
                    {
                        if(!process.HasExited) process.Kill(entireProcessTree:true);
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    }
                }
                var verified=await RunVerifier(RoleConnection(runtime));
                Assert.Equal(0,verified.Exit);
                Assert.True(string.IsNullOrEmpty(verified.Error));
                using(var output=JsonDocument.Parse(verified.Output))
                {
                    Assert.True(output.RootElement.GetProperty("verified").GetBoolean());
                    Assert.Equal(PostgresAdministratorStore.SchemaVersion,output.RootElement.GetProperty("schemaVersion").GetInt32());
                    Assert.Equal(2,output.RootElement.GetProperty("capabilityRoles").GetInt32());
                }
                foreach(var denied in new[]{
                    await RunVerifier(ScopedConnection),
                    await RunVerifier(RoleConnection(runtime),initialize:true),
                    await RunVerifier(RoleConnection(runtime),mixedArguments:true)})
                {
                    Assert.Equal(1,denied.Exit);
                    Assert.True(string.IsNullOrEmpty(denied.Output));
                    Assert.True(denied.Error.Trim() is
                        "Restored database verification failed; review private configuration." or
                        "Restored database verification requires exactly one argument.");
                }
            }
            using var tenant = Client(production);
            Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
            await CompleteFirstAccess(platform, Initial, Replacement);
            Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await platform.GetAsync("/api/admin/organizations")).StatusCode);
            var platformFactor = await Enrolment.CreateAsync(platform, clock);
            await SignInWithCode(platform, null, Replacement, clock.Code(platformFactor.Secret));
            var tenantId = await Provision(platform);
            Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, tenantId, TenantInitial)).StatusCode);
            await CompleteFirstAccess(tenant, TenantInitial, TenantReplacement);
            Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, tenantId, TenantReplacement)).StatusCode);
            var tenantFactor = await Enrolment.CreateAsync(tenant, clock);
            await SignInWithCode(tenant, tenantId, TenantReplacement, tenantFactor.RecoveryCodes[0]);
            Assert.Equal(HttpStatusCode.OK, (await tenant.GetAsync("/api/admin/organizations/current")).StatusCode);
            using (var regenerated = await SenderPost(tenant, "/api/admin/auth/mfa/recovery-codes",
                new { password = TenantReplacement, code = clock.Code(tenantFactor.Secret) }, await Csrf(tenant)))
                Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode);
            clock.NextStep();
            var member = await AddMember(tenant);
            // A colleague reset works through the authentication role; offline recovery is open to neither runtime role.
            Assert.Equal(HttpStatusCode.NoContent, (await SenderPost(tenant, "/api/admin/organizations/current/administrators/" + member + "/reset",
                new { temporaryPassword = "reset-temporary-password-1", code = clock.Code(tenantFactor.Secret) }, await Csrf(tenant))).StatusCode);
            clock.NextStep();
            foreach (var role in new[] { runtime, scoped })
            {
                await using var db = new NpgsqlConnection(RoleConnection(role));
                await db.OpenAsync();
                await using var recovery = new NpgsqlCommand("SELECT * FROM rystem_recover_administrator(NULL,'admin','hash','')", db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(() => recovery.ExecuteScalarAsync())).SqlState);
            }
            await using (var grant = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION rystem_recover_administrator(uuid,text,text,text) TO {runtime}", owner))
                await grant.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => Rystem.CommunicationServices.Infrastructures.Administration.RuntimeDatabaseGuard.ValidateAsync(
                production.Services.GetRequiredService<NpgsqlDataSource>(),
                production.Services.GetRequiredService<Rystem.CommunicationServices.Infrastructures.Administration.TenantDatabase>()));
            await using (var revoke = new NpgsqlCommand($"REVOKE EXECUTE ON FUNCTION rystem_recover_administrator(uuid,text,text,text) FROM {runtime}", owner))
                await revoke.ExecuteNonQueryAsync();
            Assert.Equal(HttpStatusCode.NoContent, (await SetMemberEnabled(tenant, member, false)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Rename(tenant, "Renamed in production", await Csrf(tenant))).StatusCode);
            var events = await tenant.GetFromJsonAsync<JsonElement>(AuditPath);
            Assert.Contains(events.EnumerateArray(), e => e.GetProperty("action").GetString() == "administrator.password_changed");
            Assert.Contains(events.EnumerateArray(), e => e.GetProperty("action").GetString() == "organization.renamed");
            Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, tenantId, false, await Csrf(platform))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await tenant.GetAsync("/api/admin/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, tenantId, true, await Csrf(platform))).StatusCode);
            await SignInWithCode(tenant, tenantId, TenantReplacement, clock.Code(tenantFactor.Secret));
            var organizations = await platform.GetFromJsonAsync<JsonElement>("/api/admin/organizations");
            Assert.Contains(organizations.EnumerateArray(), e => e.GetProperty("id").GetGuid() == tenantId && e.GetProperty("active").GetBoolean());
            var registered = await RegisterDomain(tenant, "production.rystem.com");
            Assert.False(registered.GetProperty("verified").GetBoolean());
            var domainId = registered.GetProperty("id").GetGuid();
            dns.Records[registered.GetProperty("txtName").GetString()!] = [registered.GetProperty("txtValue").GetString()!];
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + domainId + "/verify", new { }, await Csrf(tenant))).StatusCode);
            Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath)).EnumerateArray());
            using var senderResponse = await SenderPost(tenant, SendersPath, new { domainId, address = "ops@production.rystem.com" }, await Csrf(tenant));
            Assert.Equal(HttpStatusCode.Created, senderResponse.StatusCode);
            var senderId = (await senderResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            using var groupResponse = await SenderPost(tenant, SenderGroupsPath, new { name = "Operations" }, await Csrf(tenant));
            Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
            var groupId = (await groupResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await SenderPost(tenant, SenderGroupsPath + "/" + groupId + "/members/" + senderId,
                new { included = true, expectedVersion = 0 }, await Csrf(tenant))).StatusCode);
            Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(SendersPath)).EnumerateArray());
            Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(SenderGroupsPath)).EnumerateArray());
            using var issueResponse = await SenderPost(tenant,ApiKeysPath,new { name="Production integration",lifetimeDays=30,
                grants=new[] { new { action="email.send",target="sender",targetId=senderId } } },await Csrf(tenant));
            Assert.Equal(HttpStatusCode.Created,issueResponse.StatusCode);
            Assert.True(issueResponse.Headers.CacheControl?.NoStore == true);
            var issuedKey = await issueResponse.Content.ReadFromJsonAsync<JsonElement>();
            var issuedId = issuedKey.GetProperty("key").GetProperty("id").GetGuid();
            Assert.StartsWith("rystem_v1_",issuedKey.GetProperty("secret").GetString());
            var keyList = await tenant.GetFromJsonAsync<JsonElement>(ApiKeysPath);
            Assert.False(Assert.Single(keyList.EnumerateArray()).TryGetProperty("secret",out _));
            using var rotateResponse = await SenderPost(tenant,ApiKeysPath+"/"+issuedId+"/rotate",new { lifetimeDays=60 },await Csrf(tenant));
            Assert.Equal(HttpStatusCode.Created,rotateResponse.StatusCode);
            var rotatedKey = await rotateResponse.Content.ReadFromJsonAsync<JsonElement>();
            var rotatedId = rotatedKey.GetProperty("key").GetProperty("id").GetGuid();
            Assert.NotEqual(issuedId,rotatedId);
            Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(tenant,ApiKeysPath+"/"+rotatedId+"/revoke",new { },await Csrf(tenant))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(tenant,SuppressionsPath,new { address="Production@EXAMPLE.NET" },await Csrf(tenant))).StatusCode);
            using var suppressionPage=await SenderPost(tenant,SuppressionsPath+"/list",new { },await Csrf(tenant));
            Assert.Equal(HttpStatusCode.OK,suppressionPage.StatusCode);
            Assert.True(suppressionPage.Headers.CacheControl?.NoStore == true);
            var suppression=Assert.Single((await suppressionPage.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries").EnumerateArray());
            Assert.Equal("production@example.net",suppression.GetProperty("address").GetString());
            Assert.Equal("manual",suppression.GetProperty("source").GetString());
            Assert.True(suppression.GetProperty("canRelease").GetBoolean());
            Assert.False((await tenant.GetFromJsonAsync<JsonElement>(SuppressionsPath+"/hold")).GetProperty("held").GetBoolean());
            Assert.Equal(HttpStatusCode.Conflict,(await SenderPost(tenant,SuppressionsPath+"/hold/reconcile",new { revision=Guid.NewGuid() },await Csrf(tenant))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(tenant,SuppressionsPath+"/release",
                new { address="production@example.net",revision=suppression.GetProperty("revision").GetGuid(),reason="confirmed_error" },await Csrf(tenant))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + domainId + "/diagnostics", new { }, await Csrf(tenant))).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await DomainPost(tenant, "/" + domainId + "/dkim", new { }, await Csrf(tenant))).StatusCode);
            var dkim = Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + "/" + domainId + "/dkim")).EnumerateArray());
            dns.Records[dkim.GetProperty("txtName").GetString()!] = [dkim.GetProperty("txtValue").GetString()!];
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + domainId + "/dkim/" + dkim.GetProperty("id").GetGuid() + "/verify", new { }, await Csrf(tenant))).StatusCode);
            var dkimPath = "/" + domainId + "/dkim/" + dkim.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, dkimPath + "/activate", new { expectedActiveKeyId = (Guid?)null }, await Csrf(tenant))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, dkimPath + "/revoke", new { }, await Csrf(tenant))).StatusCode);
            Assert.Equal("revoked", Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + "/" + domainId + "/dkim")).EnumerateArray()).GetProperty("status").GetString());
            await using (var scopedDb = new NpgsqlConnection(RoleConnection(scoped)))
            {
                await scopedDb.OpenAsync();
                await using (var denied = new NpgsqlCommand("SELECT envelope FROM email_dkim_keys", scopedDb))
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
                await using (var denied = new NpgsqlCommand("SELECT wrapping_key_id FROM email_dkim_keys", scopedDb))
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
                await using (var denied = new NpgsqlCommand("UPDATE email_dkim_keys SET public_key='invalid'", scopedDb))
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteNonQueryAsync())).SqlState);
                await using (var noScope = new NpgsqlCommand("SELECT count(id) FROM email_dkim_keys", scopedDb))
                    Assert.Equal(0L, (long)(await noScope.ExecuteScalarAsync())!);
                await using var missingScope = new NpgsqlCommand("SELECT count(*) FROM email_domains", scopedDb);
                Assert.Equal(0L, (long)(await missingScope.ExecuteScalarAsync())!);
                await using var tx = await scopedDb.BeginTransactionAsync();
                await using var context = new NpgsqlCommand("SELECT set_config('rystem.tenant_id', @tenant, true)", scopedDb, tx);
                context.Parameters.AddWithValue("tenant", (await platform.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid().ToString());
                await context.ExecuteNonQueryAsync();
                await using var cross = new NpgsqlCommand("UPDATE email_domains SET verified_until = NULL WHERE tenant_id = @target", scopedDb, tx);
                cross.Parameters.AddWithValue("target", tenantId);
                Assert.Equal(0, await cross.ExecuteNonQueryAsync());
                await using var crossKey = new NpgsqlCommand("UPDATE email_dkim_keys SET publication_verified_until=NULL, publication_domain_version=NULL WHERE tenant_id=@target", scopedDb, tx);
                crossKey.Parameters.AddWithValue("target", tenantId);
                Assert.Equal(0, await crossKey.ExecuteNonQueryAsync());
                await tx.CommitAsync();
            }
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, "/" + domainId + "/enabled", new { enabled = false }, await Csrf(tenant))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, "/" + domainId + "/release", new { }, await Csrf(tenant))).StatusCode);
            Assert.Empty((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath)).EnumerateArray());
            using var logout = await Post(tenant, "logout", new { }, await Csrf(tenant));
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await tenant.GetAsync("/api/admin/auth/me")).StatusCode);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"DROP OWNED BY {runtime}, {scoped}; DROP ROLE {runtime}, {scoped};", owner);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private const string AuditPath = "/api/admin/organizations/current/audit";
    private const string RenamePath = "/api/admin/organizations/current/name";

    private static async Task<HttpResponseMessage> Rename(HttpClient client, string name, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RenamePath)
            { Content = JsonContent.Create(new { name }) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Audit_and_rename_are_tenant_scoped_and_exclude_credentials()
    {
        using var platform = Client();
        using var tenant = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await tenant.GetAsync(AuditPath)).StatusCode);
        var tenantId = await ReadyTenant(platform, tenant);
        var otherId = await Provision(platform, "Other tenant");
        var memberId = await AddMember(tenant);
        Assert.Equal(HttpStatusCode.NoContent, (await SetMemberEnabled(tenant, memberId, false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Rename(tenant, "New name", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Rename(tenant, "   ", await Csrf(tenant))).StatusCode);
        tenant.DefaultRequestHeaders.Add("X-Tenant-Id", otherId.ToString());
        Assert.Equal(HttpStatusCode.NoContent, (await Rename(tenant, " New name ", await Csrf(tenant))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Rename(tenant, "New name", await Csrf(tenant))).StatusCode);
        var organization = await tenant.GetFromJsonAsync<JsonElement>("/api/admin/organizations/current");
        Assert.Equal("New name", organization.GetProperty("name").GetString());
        var audit = await tenant.GetFromJsonAsync<JsonElement>(AuditPath + "?tenantId=" + otherId);
        Assert.All(audit.EnumerateArray(), e => Assert.Equal(tenantId, e.GetProperty("tenantId").GetGuid()));
        var actions = audit.EnumerateArray().Select(e => e.GetProperty("action").GetString()).ToArray();
        Assert.Contains("organization.created", actions);
        Assert.Contains("administrator.password_changed", actions);
        Assert.Contains("administrator.created", actions);
        Assert.Contains("administrator.disabled", actions);
        Assert.Single(actions, action => action == "organization.renamed");
        Assert.DoesNotContain("administrator.bootstrapped", actions);
        Assert.DoesNotContain(TenantInitial, audit.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(TenantReplacement, audit.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("passwordHash", audit.GetRawText(), StringComparison.Ordinal);
        var platformAudit = await platform.GetFromJsonAsync<JsonElement>(AuditPath);
        Assert.Contains(platformAudit.EnumerateArray(), e => e.GetProperty("action").GetString() == "administrator.bootstrapped");
        Assert.DoesNotContain(platformAudit.EnumerateArray(), e => e.GetProperty("tenantId").GetGuid() == tenantId);
        var limited = await tenant.GetFromJsonAsync<JsonElement>(AuditPath + "?limit=2");
        Assert.Equal(2, limited.GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.GetAsync(AuditPath + "?limit=101")).StatusCode);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT name FROM tenants WHERE id = @id", db);
        query.Parameters.AddWithValue("id", otherId);
        Assert.Equal("Other tenant", await query.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Source_login_limit_is_persistent_and_ignores_forwarded_headers()
    {
        using var client = Client();
        for (var i = 0; i < 20; i++)
        {
            client.DefaultRequestHeaders.Remove("X-Forwarded-For");
            client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2." + (i + 1));
            using var response = await TenantLogin(client, Guid.NewGuid(), "invalid-password");
            Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests);
        }
        await using var restarted = MakeFactory(null);
        using var fresh = Client(restarted);
        fresh.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(fresh, Initial)).StatusCode);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT count(*) FROM admin_attempt_windows WHERE bucket LIKE 'source-login:%' AND attempts = 20", db);
        Assert.Equal(1L, (long)(await query.ExecuteScalarAsync())!);
    }

    private static async Task<HttpResponseMessage> SetOrganizationActive(HttpClient client, Guid id, bool active, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/organizations/" + id + "/active")
            { Content = JsonContent.Create(new { active }) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Platform_suspension_revokes_sessions_and_reactivation_requires_fresh_login()
    {
        using var platform = Client();
        using var tenant = Client();
        var id = await ReadyTenant(platform, tenant);
        var otherId = await Provision(platform, "Unaffected");
        var bootstrapId = (await platform.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.GetAsync("/api/admin/organizations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetOrganizationActive(tenant, otherId, false, await Csrf(tenant))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetOrganizationActive(platform, id, false, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SetOrganizationActive(platform, bootstrapId, false, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetOrganizationActive(platform, Guid.NewGuid(), false, await Csrf(platform))).StatusCode);

        using var second = Client();
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, id, TenantReplacement)).StatusCode);
        var memberId = await CurrentAdminId(tenant);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var before = new NpgsqlCommand("SELECT version FROM administrators WHERE tenant_id = @tenant AND id = @id", db);
        before.Parameters.AddWithValue("tenant", id);
        before.Parameters.AddWithValue("id", memberId);
        var oldVersion = (long)(await before.ExecuteScalarAsync())!;

        Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, id, false, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, id, false, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tenant.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync(AuditPath)).StatusCode);
        using var fresh = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(fresh, id, TenantReplacement)).StatusCode);
        var organizations = await platform.GetFromJsonAsync<JsonElement>("/api/admin/organizations?limit=100");
        Assert.False(organizations.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("active").GetBoolean());
        Assert.True(organizations.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == otherId).GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await platform.GetAsync("/api/admin/organizations?limit=101")).StatusCode);
        var page = await platform.GetFromJsonAsync<JsonElement>("/api/admin/organizations?limit=1");
        Assert.Single(page.EnumerateArray());
        var next = await platform.GetFromJsonAsync<JsonElement>("/api/admin/organizations?limit=1&after=" + page[0].GetProperty("id").GetGuid());
        Assert.Single(next.EnumerateArray());
        Assert.NotEqual(page[0].GetProperty("id").GetGuid(), next[0].GetProperty("id").GetGuid());

        Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, id, true, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tenant.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/auth/me")).StatusCode);
        await using var stale = new NpgsqlCommand("SELECT rystem_create_session(@digest, @tenant, @id, @version, true)", db);
        stale.Parameters.AddWithValue("digest", new byte[32]);
        stale.Parameters.AddWithValue("tenant", id);
        stale.Parameters.AddWithValue("id", memberId);
        stale.Parameters.AddWithValue("version", oldVersion);
        Assert.Equal(false, await stale.ExecuteScalarAsync());
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(fresh, id, TenantReplacement)).StatusCode);
        var audit = await fresh.GetFromJsonAsync<JsonElement>(AuditPath);
        Assert.Single(audit.EnumerateArray(), e => e.GetProperty("action").GetString() == "organization.suspended");
        Assert.Single(audit.EnumerateArray(), e => e.GetProperty("action").GetString() == "organization.reactivated");
    }

    private const string DomainsPath = "/api/admin/email/domains";

    private const string SendersPath = "/api/admin/email/senders";
    private const string SenderGroupsPath = "/api/admin/email/sender-groups";

    private static async Task<HttpResponseMessage> SenderPost(HttpClient client, string path, object payload, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Sender_and_group_http_enforces_session_csrf_tenant_and_current_state()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var first = Client(host);
        using var second = Client(host);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync(SendersPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync(SenderGroupsPath)).StatusCode);
        var firstTenant = await ReadyTenant(platform, first);
        var secondTenant = await Provision(platform, "Other sender tenant");
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, secondTenant, TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await second.GetAsync(SendersPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SenderPost(second, SenderGroupsPath, new { name = "Blocked" }, await Csrf(second))).StatusCode);
        await CompleteFirstAccess(second, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, secondTenant, TenantReplacement)).StatusCode);

        var domain = await RegisterDomain(first, "senders.test");
        var domainId = domain.GetProperty("id").GetGuid();
        var body = new { domainId, address = "Sales@SENDERS.TEST", tenantId = secondTenant };
        Assert.Equal(HttpStatusCode.BadRequest, (await SenderPost(first, SendersPath, body, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SenderPost(first, SendersPath, body, await Csrf(first))).StatusCode);
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(first, "/" + domainId + "/verify", new { }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SenderPost(second, SendersPath, body, await Csrf(second))).StatusCode);
        using var created = await SenderPost(first, SendersPath, body, await Csrf(first));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var sender = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = sender.GetProperty("id").GetGuid();
        Assert.Equal("Sales@senders.test", sender.GetProperty("address").GetString());
        Assert.False(sender.TryGetProperty("tenantId", out _));
        Assert.Equal(HttpStatusCode.Conflict, (await SenderPost(first, SendersPath, body, await Csrf(first))).StatusCode);
        Assert.Single((await first.GetFromJsonAsync<JsonElement>(SendersPath + "?tenantId=" + secondTenant)).EnumerateArray());
        Assert.Empty((await second.GetFromJsonAsync<JsonElement>(SendersPath + "?tenantId=" + firstTenant)).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await first.GetAsync(SendersPath + "?limit=101")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SenderPost(second, SendersPath + "/" + id + "/enabled", new { enabled = false }, await Csrf(second))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await SenderPost(first, SenderGroupsPath, new { name = "Operations" }, null)).StatusCode);
        using var groupResponse = await SenderPost(first, SenderGroupsPath, new { name = "Operations" }, await Csrf(first));
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var groupId = (await groupResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var groupPath = SenderGroupsPath + "/" + groupId;
        var memberPath = groupPath + "/members/" + id;
        Assert.Equal(HttpStatusCode.NotFound, (await SenderPost(second, memberPath, new { included = true, expectedVersion = 0 }, await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SenderPost(first, memberPath, new { included = true }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SenderPost(first, memberPath, new { expectedVersion = 0 }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SenderPost(first, memberPath, new { included = true, expectedVersion = 0 }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SenderPost(first, groupPath + "/enabled", new { enabled = false, expectedVersion = 0 }, await Csrf(first))).StatusCode);
        var listed = Assert.Single((await first.GetFromJsonAsync<JsonElement>(SenderGroupsPath)).EnumerateArray());
        Assert.Equal(id, Assert.Single(listed.GetProperty("senderIds").EnumerateArray()).GetGuid());
        Assert.Equal(1L, listed.GetProperty("version").GetInt64());
        Assert.Empty((await second.GetFromJsonAsync<JsonElement>(SenderGroupsPath)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(first, "/" + domainId + "/enabled", new { enabled = false }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SenderPost(first, SendersPath + "/" + id + "/enabled", new { enabled = false }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SenderPost(first, SendersPath + "/" + id + "/enabled", new { enabled = true }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SenderPost(first, memberPath, new { included = false, expectedVersion = 1 }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SenderPost(first, memberPath, new { included = true, expectedVersion = 2 }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SenderPost(first, groupPath + "/enabled", new { enabled = false, expectedVersion = 2 }, await Csrf(first))).StatusCode);
    }

    [Fact]
    public async Task Sender_display_name_http_enforces_csrf_tenant_profile_version_and_validation()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var first = Client(host);
        using var second = Client(host);
        await ReadyTenant(platform, first);
        var secondTenant = await Provision(platform, "Other naming tenant");
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, secondTenant, TenantInitial)).StatusCode);
        await CompleteFirstAccess(second, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, secondTenant, TenantReplacement)).StatusCode);
        var domain = await RegisterDomain(first, "names.test");
        var domainId = domain.GetProperty("id").GetGuid();
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(first, "/" + domainId + "/verify", new { }, await Csrf(first))).StatusCode);

        async Task<HttpResponseMessage> Raw(HttpClient client, string path, string json, string? csrf)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
                { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
            return await client.SendAsync(request);
        }
        var csrf = await Csrf(first);
        foreach (var invalid in new[] { "\"billing@names.test\"", "\"   \"", "\"\"", "\"Acme\\u202e\"", "\"Acme\\ud800\"", "7" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Raw(first, SendersPath,
                $$"""{"domainId":"{{domainId}}","address":"sales@names.test","displayName":{{invalid}}}""", csrf)).StatusCode);
        Assert.Empty((await first.GetFromJsonAsync<JsonElement>(SendersPath)).EnumerateArray());

        using var created = await SenderPost(first, SendersPath,
            new { domainId, address = "sales@names.test", displayName = "Acme Billing" }, csrf);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var sender = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Acme Billing", sender.GetProperty("displayName").GetString());
        Assert.Equal(0L, sender.GetProperty("profileVersion").GetInt64());
        using var bare = await SenderPost(first, SendersPath, new { domainId, address = "bare@names.test" }, csrf);
        var unnamed = await bare.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, unnamed.GetProperty("displayName").ValueKind);
        var id = sender.GetProperty("id").GetGuid();
        var path = SendersPath + "/" + id + "/display-name";

        using (var anonymous = Client(host))
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await SenderPost(anonymous, path, new { displayName = "Anonymous", expectedVersion = 0 }, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SenderPost(first, path, new { displayName = "No token", expectedVersion = 0 }, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SenderPost(second, path, new { displayName = "Foreign", expectedVersion = 0 }, await Csrf(second))).StatusCode);
        // Both properties are required, so an incomplete body can never clear a name.
        foreach (var invalid in new[]
        {
            """{"expectedVersion":0}""", """{"displayName":"Acme"}""", """{"displayName":7,"expectedVersion":0}""",
            """{"displayName":"Acme","expectedVersion":-1}""", """{"displayName":"a<b","expectedVersion":0}""",
            """{"displayName":"","expectedVersion":0}""", """{"displayName":"Acme\ud800","expectedVersion":0}""",
            """{"displayName":"Acme\r\nBcc: hidden","expectedVersion":0}"""
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await Raw(first, path, invalid, csrf)).StatusCode);

        using var renamed = await SenderPost(first, path, new { displayName = "Support Team", expectedVersion = 0 }, csrf);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var body = await renamed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Support Team", body.GetProperty("displayName").GetString());
        Assert.Equal(1L, body.GetProperty("profileVersion").GetInt64());
        Assert.Equal(0L, body.GetProperty("version").GetInt64());
        Assert.Equal(HttpStatusCode.Conflict, (await SenderPost(first, path, new { displayName = "Stale", expectedVersion = 0 }, csrf)).StatusCode);
        using var cleared = await SenderPost(first, path, new { displayName = (string?)null, expectedVersion = 1 }, csrf);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var listed = Assert.Single((await first.GetFromJsonAsync<JsonElement>(SendersPath)).EnumerateArray(),
            x => x.GetProperty("id").GetGuid() == id);
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("displayName").ValueKind);
        Assert.Equal(2L, listed.GetProperty("profileVersion").GetInt64());
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var audit = new NpgsqlCommand(
            $"SELECT count(*) FROM email_sender_audit WHERE sender_id='{id}' AND action='sender.display_name_changed'", db);
        Assert.Equal(2L, (long)(await audit.ExecuteScalarAsync())!);
    }

    private const string SuppressionsPath = "/api/admin/email/suppressions";

    [Fact]
    public async Task Suppression_http_enforces_session_csrf_tenant_and_private_pagination()
    {
        await using var host=MakeFactory(Initial);
        using var platform=Client(host);
        using var first=Client(host);
        using var second=Client(host);
        Assert.Equal(HttpStatusCode.Unauthorized,(await SenderPost(first,SuppressionsPath,new { address="a@example.net" },null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await SenderPost(first,SuppressionsPath+"/list",new { },null)).StatusCode);
        var firstTenant=await ReadyTenant(platform,first);
        var secondTenant=await Provision(platform,"Other suppression tenant");
        Assert.Equal(HttpStatusCode.OK,(await TenantLogin(second,secondTenant,TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await SenderPost(second,SuppressionsPath,new { address="a@example.net" },await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await SenderPost(second,SuppressionsPath+"/list",new { },await Csrf(second))).StatusCode);
        await CompleteFirstAccess(second,TenantInitial,TenantReplacement);
        Assert.Equal(HttpStatusCode.OK,(await TenantLogin(second,secondTenant,TenantReplacement)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath,new { address="a@example.net" },null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/list",new { },null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath,new { address="invalid" },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath,new { address="a@example.net",tenantId=secondTenant },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/list",new { tenantId=secondTenant },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/list",new { limit=101 },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/list",new { after="invalid" },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,SuppressionsPath,new { address="A@EXAMPLE.NET" },await Csrf(first))).StatusCode);
        using var firstPage=await SenderPost(first,SuppressionsPath+"/list",new { limit=1 },await Csrf(first));
        Assert.Equal(HttpStatusCode.OK,firstPage.StatusCode);
        Assert.True(firstPage.Headers.CacheControl?.NoStore == true);
        var original=await firstPage.Content.ReadFromJsonAsync<JsonElement>();
        var firstEntry=Assert.Single(original.GetProperty("entries").EnumerateArray());
        Assert.Equal("a@example.net",firstEntry.GetProperty("address").GetString());
        Assert.Equal("manual",firstEntry.GetProperty("source").GetString());
        Assert.NotEqual(Guid.Empty,firstEntry.GetProperty("actorId").GetGuid());
        Assert.Equal("a@example.net",original.GetProperty("nextAfter").GetString());
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,SuppressionsPath,new { address="a@example.net" },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,SuppressionsPath,new { address="z@example.net" },await Csrf(first))).StatusCode);
        using var secondPage=await SenderPost(first,SuppressionsPath+"/list",new { after="A@EXAMPLE.NET",limit=10 },await Csrf(first));
        Assert.Equal(HttpStatusCode.OK,secondPage.StatusCode);
        var page=await secondPage.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("z@example.net",Assert.Single(page.GetProperty("entries").EnumerateArray()).GetProperty("address").GetString());
        Assert.Equal(JsonValueKind.Null,page.GetProperty("nextAfter").ValueKind);
        using var all=await SenderPost(first,SuppressionsPath+"/list",new { },await Csrf(first));
        var entries=(await all.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(2,entries.Length);
        Assert.Equal(firstEntry.GetProperty("createdAt").GetString(),entries[0].GetProperty("createdAt").GetString());
        Assert.Equal(firstEntry.GetProperty("actorId").GetGuid(),entries[0].GetProperty("actorId").GetGuid());
        using var foreign=await SenderPost(second,SuppressionsPath+"/list",new { },await Csrf(second));
        Assert.Equal(HttpStatusCode.OK,foreign.StatusCode);
        Assert.Empty((await foreign.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(second,SuppressionsPath,new { address="other@example.net" },await Csrf(second))).StatusCode);
        using var own=await SenderPost(second,SuppressionsPath+"/list",new { },await Csrf(second));
        Assert.Equal("other@example.net",Assert.Single((await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries").EnumerateArray()).GetProperty("address").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized,(await Client(host).GetAsync(SuppressionsPath+"/hold")).StatusCode);
        Assert.False((await first.GetFromJsonAsync<JsonElement>(SuppressionsPath+"/hold")).GetProperty("held").GetBoolean());
        Assert.False((await second.GetFromJsonAsync<JsonElement>(SuppressionsPath+"/hold")).GetProperty("held").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/hold/reconcile",new { revision=Guid.NewGuid() },null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await SenderPost(first,SuppressionsPath+"/hold/reconcile",new { revision=Guid.NewGuid() },await Csrf(first))).StatusCode);
        var revision=firstEntry.GetProperty("revision").GetGuid();
        var release=new { address="A@EXAMPLE.NET",revision,reason="confirmed_error" };
        Assert.True(firstEntry.GetProperty("canRelease").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/release",release,null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,SuppressionsPath+"/release",new { release.address,release.revision,reason="other" },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await SenderPost(second,SuppressionsPath+"/release",release,await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,SuppressionsPath+"/release",release,await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await SenderPost(first,SuppressionsPath+"/release",release,await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,SuppressionsPath,new { address="a@example.net" },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await SenderPost(first,SuppressionsPath+"/release",release,await Csrf(first))).StatusCode);
        using var readded=await SenderPost(first,SuppressionsPath+"/list",new { limit=1 },await Csrf(first));
        Assert.NotEqual(revision,Assert.Single((await readded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("entries").EnumerateArray()).GetProperty("revision").GetGuid());
    }

    private const string ApiKeysPath = "/api/admin/email/api-keys";

    [Fact]
    public async Task Api_key_http_discloses_secret_only_on_success_and_enforces_tenant_lifecycle()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var first = Client(host);
        using var second = Client(host);
        Assert.Equal(HttpStatusCode.Unauthorized,(await first.GetAsync(ApiKeysPath)).StatusCode);
        var firstTenant = await ReadyTenant(platform,first);
        var secondTenant = await Provision(platform,"Other key tenant");
        Assert.Equal(HttpStatusCode.OK,(await TenantLogin(second,secondTenant,TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await second.GetAsync(ApiKeysPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await SenderPost(second,ApiKeysPath,new { name="Blocked",lifetimeDays=30,grants=Array.Empty<object>() },await Csrf(second))).StatusCode);
        await CompleteFirstAccess(second,TenantInitial,TenantReplacement);
        Assert.Equal(HttpStatusCode.OK,(await TenantLogin(second,secondTenant,TenantReplacement)).StatusCode);
        var domain = await RegisterDomain(first,"keys.test");
        var domainId = domain.GetProperty("id").GetGuid();
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK,(await DomainPost(first,"/"+domainId+"/verify",new { },await Csrf(first))).StatusCode);
        using var senderResponse = await SenderPost(first,SendersPath,new { domainId,address="ops@keys.test" },await Csrf(first));
        Assert.Equal(HttpStatusCode.Created,senderResponse.StatusCode);
        var senderId = (await senderResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var grant = new { action="email.send",target="sender",targetId=senderId };
        var body = new { name="Integration",lifetimeDays=30,grants=new[] { grant } };
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,ApiKeysPath,body,null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,ApiKeysPath,new { body.name,body.grants },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,ApiKeysPath,new { body.name,body.lifetimeDays,grants=new[] { grant,grant } },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,ApiKeysPath,new { body.name,body.lifetimeDays,grants=new[] { new { action="*",grant.target,grant.targetId } } },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,ApiKeysPath,new { body.name,body.lifetimeDays,body.grants,tenantId=secondTenant },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await SenderPost(second,ApiKeysPath,body,await Csrf(second))).StatusCode);
        using var created = await SenderPost(first,ApiKeysPath,body,await Csrf(first));
        Assert.Equal(HttpStatusCode.Created,created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore == true);
        var response = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = response.GetProperty("key").GetProperty("id").GetGuid();
        var secret = response.GetProperty("secret").GetString()!;
        Assert.StartsWith("rystem_v1_",secret);
        Assert.False(response.GetProperty("key").TryGetProperty("digest",out _));
        Assert.False(response.GetProperty("key").TryGetProperty("secret",out _));
        var listed = await first.GetFromJsonAsync<JsonElement>(ApiKeysPath+"?tenantId="+secondTenant);
        var key = Assert.Single(listed.EnumerateArray());
        Assert.Equal(id,key.GetProperty("id").GetGuid());
        Assert.Equal("sender",Assert.Single(key.GetProperty("grants").EnumerateArray()).GetProperty("target").GetString());
        Assert.DoesNotContain(secret,listed.GetRawText(),StringComparison.Ordinal);
        Assert.False(key.TryGetProperty("digest",out _));
        Assert.Empty((await second.GetFromJsonAsync<JsonElement>(ApiKeysPath+"?tenantId="+firstTenant)).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest,(await first.GetAsync(ApiKeysPath+"?limit=101")).StatusCode);
        var rotatePath = ApiKeysPath+"/"+id+"/rotate";
        var revokePath = ApiKeysPath+"/"+id+"/revoke";
        Assert.Equal(HttpStatusCode.NotFound,(await SenderPost(second,rotatePath,new { lifetimeDays=30 },await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await SenderPost(second,revokePath,new { },await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,rotatePath,new { lifetimeDays=30 },null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,rotatePath,new { lifetimeDays=30,grants=new[] { grant } },await Csrf(first))).StatusCode);
        using var rotated = await SenderPost(first,rotatePath,new { lifetimeDays=60 },await Csrf(first));
        Assert.Equal(HttpStatusCode.Created,rotated.StatusCode);
        Assert.True(rotated.Headers.CacheControl?.NoStore == true);
        var replacement = await rotated.Content.ReadFromJsonAsync<JsonElement>();
        var newId = replacement.GetProperty("key").GetProperty("id").GetGuid();
        var newSecret = replacement.GetProperty("secret").GetString()!;
        Assert.NotEqual(id,newId);
        Assert.NotEqual(secret,newSecret);
        using var repeated = await SenderPost(first,rotatePath,new { lifetimeDays=30 },await Csrf(first));
        Assert.Equal(HttpStatusCode.Conflict,repeated.StatusCode);
        Assert.DoesNotContain("rystem_v1_",await repeated.Content.ReadAsStringAsync(),StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest,(await SenderPost(first,ApiKeysPath+"/"+newId+"/revoke",new { },null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,ApiKeysPath+"/"+newId+"/revoke",new { },await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await SenderPost(first,ApiKeysPath+"/"+newId+"/revoke",new { },await Csrf(first))).StatusCode);
        listed = await first.GetFromJsonAsync<JsonElement>(ApiKeysPath);
        var old = Assert.Single(listed.EnumerateArray(),x=>x.GetProperty("id").GetGuid()==id);
        Assert.Equal(newId,old.GetProperty("replacedBy").GetGuid());
        Assert.NotEqual(JsonValueKind.Null,old.GetProperty("revokedAt").ValueKind);
        var current = Assert.Single(listed.EnumerateArray(),x=>x.GetProperty("id").GetGuid()==newId);
        Assert.NotEqual(JsonValueKind.Null,current.GetProperty("revokedAt").ValueKind);
        Assert.DoesNotContain(secret,listed.GetRawText(),StringComparison.Ordinal);
        Assert.DoesNotContain(newSecret,listed.GetRawText(),StringComparison.Ordinal);
    }

    private sealed class TestDns : Rystem.CommunicationServices.Business.Email.IDomainDns
    {
        public Dictionary<string, string[]> Records { get; } = new(StringComparer.Ordinal);
        public bool Unavailable { get; set; }
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public Func<CancellationToken, Task>? BeforeReply { get; set; }
        public async Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            var callback = BeforeReply;
            if (callback is not null) await callback(ct);
            return Unavailable ? null : Records.TryGetValue(name, out var values) ? values : [];
        }
    }

    private static async Task<HttpResponseMessage> DomainPost(HttpClient client, string path, object payload, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, DomainsPath + path)
            { Content = JsonContent.Create(payload) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> RegisterDomain(HttpClient client, string name)
    {
        using var response = await DomainPost(client, "", new { name }, await Csrf(client));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Domain_ownership_requires_exact_txt_and_is_unique_across_tenants()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var first = Client(host);
        using var second = Client(host);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync(DomainsPath)).StatusCode);
        var firstTenant = await ReadyTenant(platform, first);
        var secondTenant = await Provision(platform, "Second");
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, secondTenant, TenantInitial)).StatusCode);
        await CompleteFirstAccess(second, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, secondTenant, TenantReplacement)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(first, "", new { name = "https://example.test" }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(first, "", new { name = "example.test" }, null)).StatusCode);
        var a = await RegisterDomain(first, " EXAMPLE.Test. ");
        var b = await RegisterDomain(second, "example.test");
        var id = a.GetProperty("id").GetGuid();
        var other = b.GetProperty("id").GetGuid();
        Assert.Equal("example.test", a.GetProperty("name").GetString());
        Assert.False(a.GetProperty("verified").GetBoolean());
        var record = a.GetProperty("txtName").GetString()!;
        var token = a.GetProperty("txtValue").GetString()!;
        Assert.Equal("_rystem-verification.example.test", record);
        Assert.NotEqual(token, b.GetProperty("txtValue").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(first, "", new { name = "example.test" }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(second, "/" + id + "/verify", new { }, await Csrf(second))).StatusCode);
        dns.Records[record] = ["prefix" + token];
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        dns.Records[record] = [token, b.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(second, "/" + other + "/verify", new { }, await Csrf(second))).StatusCode);
        var list = await first.GetFromJsonAsync<JsonElement>(DomainsPath + "?tenantId=" + secondTenant);
        Assert.Single(list.EnumerateArray());
        Assert.Equal(firstTenant, list[0].GetProperty("tenantId").GetGuid());
        Assert.True(list[0].GetProperty("verified").GetBoolean());
        var until = list[0].GetProperty("verifiedUntil").GetDateTimeOffset();
        Assert.True(until > DateTimeOffset.UtcNow);
        dns.Unavailable = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        list = await first.GetFromJsonAsync<JsonElement>(DomainsPath);
        Assert.Equal(until, list[0].GetProperty("verifiedUntil").GetDateTimeOffset());
        dns.Unavailable = false;
        await using (var db = new NpgsqlConnection(ScopedConnection))
        {
            await db.OpenAsync();
            await using var expire = new NpgsqlCommand("UPDATE email_domains SET verified_until = now() - interval '1 second' WHERE tenant_id = @tenant AND id = @id", db);
            expire.Parameters.AddWithValue("tenant", firstTenant);
            expire.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }
        list = await first.GetFromJsonAsync<JsonElement>(DomainsPath);
        Assert.False(list[0].GetProperty("verified").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        dns.Records[record] = [];
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        list = await first.GetFromJsonAsync<JsonElement>(DomainsPath);
        Assert.False(list[0].GetProperty("verified").GetBoolean());
        // A missing proof disables sending eligibility but does not transfer ownership.
        dns.Records[record] = [b.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(second, "/" + other + "/verify", new { }, await Csrf(second))).StatusCode);
    }

    [Fact]
    public async Task Domain_disable_and_release_require_fresh_proof_and_never_reuse_identity()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var first = Client(host);
        using var second = Client(host);
        var tenantId = await ReadyTenant(platform, first);
        var otherTenant = await Provision(platform, "Other");
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, otherTenant, TenantInitial)).StatusCode);
        await CompleteFirstAccess(second, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(second, otherTenant, TenantReplacement)).StatusCode);
        var a = await RegisterDomain(first, "release.example");
        var b = await RegisterDomain(second, "release.example");
        var id = a.GetProperty("id").GetGuid();
        var otherId = b.GetProperty("id").GetGuid();
        var record = a.GetProperty("txtName").GetString()!;
        var token = a.GetProperty("txtValue").GetString()!;
        var otherToken = b.GetProperty("txtValue").GetString()!;
        dns.Records[record] = [token, otherToken];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(first, "/" + id + "/enabled", new { enabled = false }, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(second, "/" + id + "/release", new { }, await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(first, "/" + id + "/enabled", new { enabled = false }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(first, "/" + id + "/enabled", new { enabled = false }, await Csrf(first))).StatusCode);
        var list = await first.GetFromJsonAsync<JsonElement>(DomainsPath);
        Assert.False(list[0].GetProperty("enabled").GetBoolean());
        Assert.False(list[0].GetProperty("verified").GetBoolean());
        Assert.True(list[0].GetProperty("claimed").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(second, "/" + otherId + "/verify", new { }, await Csrf(second))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(first, "/" + id + "/enabled", new { enabled = true }, await Csrf(first))).StatusCode);
        list = await first.GetFromJsonAsync<JsonElement>(DomainsPath);
        Assert.True(list[0].GetProperty("enabled").GetBoolean());
        Assert.False(list[0].GetProperty("verified").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);

        // A DNS lookup begun before retirement cannot reclaim a released identity.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dns.BeforeReply = async ct => { entered.TrySetResult(); await resume.Task.WaitAsync(ct); };
        var pending = DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(first, "/" + id + "/release", new { }, await Csrf(first))).StatusCode);
        }
        finally { resume.TrySetResult(); }
        Assert.Equal(HttpStatusCode.Conflict, (await pending).StatusCode);
        dns.BeforeReply = null;
        Assert.Empty((await first.GetFromJsonAsync<JsonElement>(DomainsPath)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(first, "/" + id + "/enabled", new { enabled = true }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(first, "/" + id + "/verify", new { }, await Csrf(first))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(second, "/" + otherId + "/verify", new { }, await Csrf(second))).StatusCode);
        var replacement = await RegisterDomain(first, "release.example");
        Assert.NotEqual(id, replacement.GetProperty("id").GetGuid());
        Assert.NotEqual(token, replacement.GetProperty("txtValue").GetString());
        Assert.False(replacement.GetProperty("verified").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(first, "/" + replacement.GetProperty("id").GetGuid() + "/verify", new { }, await Csrf(first))).StatusCode);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT action FROM email_domain_audit WHERE tenant_id = @tenant AND domain_id = @id AND action IN ('domain.disabled','domain.enabled','domain.released') ORDER BY action", db);
        query.Parameters.AddWithValue("tenant", tenantId);
        query.Parameters.AddWithValue("id", id);
        await using var reader = await query.ExecuteReaderAsync();
        var actions = new List<string>();
        while (await reader.ReadAsync()) actions.Add(reader.GetString(0));
        Assert.Equal(new[] { "domain.disabled", "domain.enabled", "domain.released" }, actions);
    }

    [Fact]
    public async Task Manual_dns_budget_is_per_tenant_and_survives_restart()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var registration = await RegisterDomain(tenant, "budget.example");
        var id = registration.GetProperty("id").GetGuid();
        var other = await RegisterDomain(tenant, "other.example");
        var otherId = other.GetProperty("id").GetGuid();
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.UnprocessableEntity,
                (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        await using var restart = MakeFactory(null).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var fresh = Client(restart);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(fresh, tenantId, TenantReplacement)).StatusCode);
        var blocked = await DomainPost(fresh, "/" + otherId + "/verify", new { }, await Csrf(fresh));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), blocked.Headers.RetryAfter?.Delta);
        Assert.Equal(10, dns.Calls);
        var platformDomain = await RegisterDomain(platform, "budget.example");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(platform,
            "/" + platformDomain.GetProperty("id").GetGuid() + "/verify", new { }, await Csrf(platform))).StatusCode);
        Assert.Equal(11, dns.Calls);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var expire = new NpgsqlCommand("UPDATE email_domain_query_windows SET started_at = now() - interval '61 seconds' WHERE tenant_id = @tenant", db);
        expire.Parameters.AddWithValue("tenant", tenantId);
        Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(fresh, "/" + otherId + "/verify", new { }, await Csrf(fresh))).StatusCode);
        Assert.Equal(12, dns.Calls);
    }

    [Fact]
    public async Task Periodic_dns_leases_are_exclusive_recoverable_and_invalidated_by_lifecycle()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var registration = await RegisterDomain(tenant, "refresh.example");
        var id = registration.GetProperty("id").GetGuid();
        dns.Records[registration.GetProperty("txtName").GetString()!] = [registration.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        await RegisterDomain(tenant, "pending.example");
        await using var owner = new NpgsqlConnection(ScopedConnection);
        await owner.OpenAsync();
        var role = "dns_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS", owner))
            await create.ExecuteNonQueryAsync();
        try
        {
            await using (var setup = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA {schema} TO {role};
                GRANT EXECUTE ON FUNCTION rystem_dns_claim(), rystem_dns_complete(uuid, uuid, uuid, bigint, integer), rystem_dns_dkim_claim(), rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[]) TO {role};
                """, owner))
                await setup.ExecuteNonQueryAsync();
            var workerConnection = new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password }.ConnectionString;
            await using var first = new NpgsqlConnection(workerConnection);
            await using var second = new NpgsqlConnection(workerConnection);
            await first.OpenAsync();
            await second.OpenAsync();
            await using (var denied = new NpgsqlCommand("SELECT * FROM email_domains", first))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            await using (var denied = new NpgsqlCommand("SELECT * FROM rystem_find_bootstrap()", first))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            await using (var denied = new NpgsqlCommand("SELECT * FROM email_dns_global_budget", first))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            await using (var denied = new NpgsqlCommand("SELECT rystem_dns_reserve_manual()", first))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            await using (var denied = new NpgsqlCommand("SELECT rystem_dns_reserve_budget(false)", first))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);

            async Task ForceDue(bool expireLease = false)
            {
                await using var command = new NpgsqlCommand(
                    "UPDATE email_domains SET next_check_at = now() - interval '1 minute'" +
                    (expireLease ? ", lease_until = now() - interval '1 second'" : "") +
                    " WHERE tenant_id = @tenant AND id = @id", owner);
                command.Parameters.AddWithValue("tenant", tenantId);
                command.Parameters.AddWithValue("id", id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            static async Task<(Guid Lease, long Version)?> Claim(NpgsqlConnection db)
            {
                await using var command = new NpgsqlCommand("SELECT * FROM rystem_dns_claim()", db);
                await using var reader = await command.ExecuteReaderAsync();
                return await reader.ReadAsync() ? (reader.GetGuid(4), reader.GetInt64(5)) : null;
            }
            async Task<bool> Complete(NpgsqlConnection db, (Guid Lease, long Version) lease, int outcome)
            {
                await using var command = new NpgsqlCommand("SELECT rystem_dns_complete(@tenant,@id,@lease,@version,@outcome)", db);
                command.Parameters.AddWithValue("tenant", tenantId);
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("lease", lease.Lease);
                command.Parameters.AddWithValue("version", lease.Version);
                command.Parameters.AddWithValue("outcome", outcome);
                return (bool)(await command.ExecuteScalarAsync())!;
            }
            Assert.Null(await Claim(first));
            await ForceDue();
            var claims = await Task.WhenAll(Claim(first), Claim(second));
            var original = Assert.Single(claims, x => x.HasValue)!.Value;
            await ForceDue(true);
            var recovered = (await Claim(second))!.Value;
            Assert.NotEqual(original.Lease, recovered.Lease);
            Assert.False(await Complete(first, original, 1));
            Assert.True(await Complete(second, recovered, 1));
            Assert.False(await Complete(second, recovered, 1));
            Assert.Null(await Claim(first));

            await using var authSource = NpgsqlDataSource.Create(ScopedConnection);
            await using var scopedDatabase = new Rystem.CommunicationServices.Infrastructures.Administration.TenantDatabase(authSource, null);
            await using var store = new Rystem.CommunicationServices.Infrastructures.Email.PostgresDnsRefreshStore(workerConnection);
            await store.ValidateAsync(authSource, scopedDatabase, CancellationToken.None);
            await using var privilegedStore = new Rystem.CommunicationServices.Infrastructures.Email.PostgresDnsRefreshStore(ScopedConnection);
            await Assert.ThrowsAsync<InvalidOperationException>(() => privilegedStore.ValidateAsync(authSource, scopedDatabase, CancellationToken.None));
            var service = new Rystem.CommunicationServices.Business.Email.DomainRefreshService(store, dns,
                new Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy(true));
            await ForceDue();
            Assert.True(await service.RunOnceAsync(CancellationToken.None));
            Assert.False(await service.RunOnceAsync(CancellationToken.None));
            await ForceDue();
            var callsBeforePolicy = dns.Calls;
            var strictWorker = new Rystem.CommunicationServices.Business.Email.DomainRefreshService(store, dns,
                new Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy());
            Assert.True(await strictWorker.RunOnceAsync(CancellationToken.None));
            Assert.Equal(callsBeforePolicy, dns.Calls);

            await ForceDue();
            var missing = (await Claim(first))!.Value;
            Assert.True(await Complete(first, missing, 0));
            var list = await tenant.GetFromJsonAsync<JsonElement>(DomainsPath);
            Assert.False(list.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("verified").GetBoolean());
            await ForceDue();
            var unavailable = (await Claim(first))!.Value;
            Assert.True(await Complete(first, unavailable, 2));
            Assert.Null(await Claim(second));
            await ForceDue();
            var stale = (await Claim(first))!.Value;
            Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, tenantId, false, await Csrf(platform))).StatusCode);
            Assert.Null(await Claim(second));
            Assert.Equal(HttpStatusCode.NoContent, (await SetOrganizationActive(platform, tenantId, true, await Csrf(platform))).StatusCode);
            Assert.False(await Complete(first, stale, 1));
            using var fresh = Client(host);
            Assert.Equal(HttpStatusCode.OK, (await TenantLogin(fresh, tenantId, TenantReplacement)).StatusCode);
            await ForceDue();
            var retired = (await Claim(first))!.Value;
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(fresh, "/" + id + "/release", new { }, await Csrf(fresh))).StatusCode);
            Assert.False(await Complete(first, retired, 1));
            Assert.Null(await Claim(second));
            await using var audit = new NpgsqlCommand("SELECT count(*) FROM email_domain_audit WHERE tenant_id = @tenant AND domain_id = @id AND actor_administrator_id IS NULL", owner);
            audit.Parameters.AddWithValue("tenant", tenantId);
            audit.Parameters.AddWithValue("id", id);
            Assert.Equal(5L, (long)(await audit.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand($"DROP OWNED BY {role}; DROP ROLE {role};", owner);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Public_suffix_policy_blocks_private_zones_and_legacy_proof_without_dns()
    {
        var dns = new TestDns();
        await using var oldHost = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(oldHost);
        using var tenant = Client(oldHost);
        var tenantId = await ReadyTenant(platform, tenant);
        var legacy = await RegisterDomain(tenant, "legacy.example");
        var id = legacy.GetProperty("id").GetGuid();
        dns.Records[legacy.GetProperty("txtName").GetString()!] = [legacy.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        var calls = dns.Calls;
        await using var strict = MakeFactory(null).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDns:AllowTestDomains"] = "false"
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        using var client = Client(strict);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(client, tenantId, TenantReplacement)).StatusCode);
        var list = await client.GetFromJsonAsync<JsonElement>(DomainsPath);
        Assert.False(list[0].GetProperty("verified").GetBoolean());
        Assert.False(list[0].GetProperty("policyAllowed").GetBoolean());
        Assert.True(list[0].GetProperty("claimed").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(client, "/" + id + "/verify", new { }, await Csrf(client))).StatusCode);
        Assert.Equal(calls, dns.Calls);
        foreach (var name in new[] { "co.uk", "blogspot.com", "a.ck", "office.local", "host.internal", "test.invalid", "host.example", "a.unknownsuffix" })
            Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(client, "", new { name }, await Csrf(client))).StatusCode);
        foreach (var name in new[] { "example.co.uk", "myblog.blogspot.com", "b.a.ck", "www.ck", "bücher.de" })
            await RegisterDomain(client, name);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT claimed AND verified_until IS NULL FROM email_domains WHERE tenant_id = @tenant AND id = @id", db);
        query.Parameters.AddWithValue("tenant", tenantId);
        query.Parameters.AddWithValue("id", id);
        Assert.Equal(true, await query.ExecuteScalarAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(client, "/" + id + "/release", new { }, await Csrf(client))).StatusCode);
    }

    [Fact]
    public async Task Global_dns_budget_is_shared_by_manual_and_worker_and_survives_restart()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "global.example");
        var id = domain.GetProperty("id").GetGuid();
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        await using var owner = new NpgsqlConnection(ScopedConnection);
        await owner.OpenAsync();
        async Task Seed(int manual, int worker, bool expired = false)
        {
            await using var cmd = new NpgsqlCommand("""
                UPDATE email_dns_global_budget SET manual_attempts = @manual, worker_attempts = @worker,
                    started_at = clock_timestamp() - CASE WHEN @expired THEN interval '61 seconds' ELSE interval '0 seconds' END
                WHERE singleton
                """, owner);
            cmd.Parameters.AddWithValue("manual", manual);
            cmd.Parameters.AddWithValue("worker", worker);
            cmd.Parameters.AddWithValue("expired", expired);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        async Task ForceDue()
        {
            await using var cmd = new NpgsqlCommand("UPDATE email_domains SET next_check_at = now() - interval '1 minute' WHERE tenant_id = @tenant AND id = @id", owner);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        async Task<long> Version()
        {
            await using var cmd = new NpgsqlCommand("SELECT verification_version FROM email_domains WHERE tenant_id = @tenant AND id = @id", owner);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("id", id);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        var pending = await RegisterDomain(tenant, "other-global.example");
        var pendingId = pending.GetProperty("id").GetGuid();
        await Seed(60, 59);
        await ForceDue();
        var version = await Version();
        await using (var claim = new NpgsqlCommand("SELECT count(*) FROM rystem_dns_claim()", owner))
            Assert.Equal(1L, (long)(await claim.ExecuteScalarAsync())!);
        Assert.Equal(version + 1, await Version());
        var calls = dns.Calls;
        await using var restart = MakeFactory(null).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var fresh = Client(restart);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(fresh, tenantId, TenantReplacement)).StatusCode);
        var blocked = await DomainPost(fresh, "/" + pendingId + "/verify", new { }, await Csrf(fresh));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), blocked.Headers.RetryAfter?.Delta);
        Assert.Equal(calls, dns.Calls);
        await using (var clear = new NpgsqlCommand("UPDATE email_domains SET lease_id = NULL, lease_until = NULL WHERE tenant_id = @tenant AND id = @id", owner))
        {
            clear.Parameters.AddWithValue("tenant", tenantId);
            clear.Parameters.AddWithValue("id", id);
            await clear.ExecuteNonQueryAsync();
        }
        await Seed(30, 90);
        var beforeDenied = await Version();
        await using (var claim = new NpgsqlCommand("SELECT count(*) FROM rystem_dns_claim()", owner))
            Assert.Equal(0L, (long)(await claim.ExecuteScalarAsync())!);
        Assert.Equal(beforeDenied, await Version());
        await Seed(90, 0);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DomainPost(fresh, "/" + pendingId + "/verify", new { }, await Csrf(fresh))).StatusCode);
        await Seed(90, 30, true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(fresh, "/" + pendingId + "/verify", new { }, await Csrf(fresh))).StatusCode);
        Assert.Equal(calls + 1, dns.Calls);
        await Seed(59, 60);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var connection = new NpgsqlConnection(ScopedConnection);
            await connection.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT rystem_dns_reserve_manual()", connection);
            return (bool)(await cmd.ExecuteScalarAsync())!;
        }));
        Assert.Single(results, x => x);
        await using var count = new NpgsqlCommand("SELECT manual_attempts + worker_attempts FROM email_dns_global_budget WHERE singleton", owner);
        Assert.Equal(120, (int)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Publication_diagnostics_are_tenant_scoped_bounded_and_do_not_mutate_verification()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns)));
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "diagnostics.example");
        var id = domain.GetProperty("id").GetGuid();
        var route = "/" + id + "/diagnostics";
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(tenant, route, new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(0, dns.Calls);
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        dns.Records["diagnostics.example"] = ["other=record", "v=spf1 -all"];
        dns.Records["_dmarc.diagnostics.example"] = ["v=DMARC1; p=reject; adkim=s"];
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(platform, route, new { }, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(tenant, route, new { }, null)).StatusCode);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        async Task<string> State()
        {
            await using var cmd = new NpgsqlCommand("SELECT row(verified_until, verification_version, next_check_at, lease_id, lease_until)::text FROM email_domains WHERE tenant_id = @tenant AND id = @id", db);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("id", id);
            return (string)(await cmd.ExecuteScalarAsync())!;
        }
        var state = await State();
        var result = await DomainPost(tenant, route, new { }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("present", body.GetProperty("spf").GetProperty("status").GetString());
        Assert.Equal("present", body.GetProperty("dmarc").GetProperty("status").GetString());
        Assert.Equal("reject", body.GetProperty("dmarc").GetProperty("policy").GetString());
        Assert.Equal("s", body.GetProperty("dmarc").GetProperty("dkimAlignment").GetString());
        Assert.Equal(3, dns.Calls);
        Assert.Equal(state, await State());
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, route, new { }, await Csrf(tenant))).StatusCode);
        var blocked = await DomainPost(tenant, route, new { }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(9, dns.Calls);
        Assert.Equal(state, await State());
        await using var quota = new NpgsqlCommand("SELECT attempts FROM email_domain_query_windows WHERE tenant_id=@tenant", db);
        quota.Parameters.AddWithValue("tenant", tenantId);
        Assert.Equal(9, (int)(await quota.ExecuteScalarAsync())!);

        // A two-query reservation must roll back both counters when the last global slot is insufficient.
        await using (var reset = new NpgsqlCommand("UPDATE email_domain_query_windows SET attempts=1, started_at=now() WHERE tenant_id=@tenant; UPDATE email_dns_global_budget SET manual_attempts=59, worker_attempts=60, started_at=now() WHERE singleton", db))
        {
            reset.Parameters.AddWithValue("tenant", tenantId);
            await reset.ExecuteNonQueryAsync();
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DomainPost(tenant, route, new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(1, (int)(await quota.ExecuteScalarAsync())!);
        await using (var total = new NpgsqlCommand("SELECT manual_attempts+worker_attempts FROM email_dns_global_budget WHERE singleton", db))
            Assert.Equal(119, (int)(await total.ExecuteScalarAsync())!);
        Assert.Equal(9, dns.Calls);
        await using (var reset = new NpgsqlCommand("UPDATE email_dns_global_budget SET manual_attempts=0, worker_attempts=0 WHERE singleton", db))
            await reset.ExecuteNonQueryAsync();

        dns.Unavailable = true;
        var unavailable = await DomainPost(tenant, route, new { }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.OK, unavailable.StatusCode);
        var partial = await unavailable.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("unavailable", partial.GetProperty("spf").GetProperty("status").GetString());
        Assert.Equal("unavailable", partial.GetProperty("dmarc").GetProperty("status").GetString());
        Assert.Equal(state, await State());
        dns.Unavailable = false;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dns.BeforeReply = async ct =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(ct);
        };
        var inFlight = DomainPost(tenant, route, new { }, await Csrf(tenant));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, "/" + id + "/release", new { }, await Csrf(tenant))).StatusCode);
        }
        finally { resume.TrySetResult(); }
        Assert.Equal(HttpStatusCode.Conflict, (await inFlight).StatusCode);
    }

    [Fact]
    public async Task Pending_dkim_keys_are_public_only_tenant_scoped_persistent_and_bounded()
    {
        var dns = new TestDns();
        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        WebApplicationFactory<Program> DkimHost(string? initial) => MakeFactory(initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "test-kek",
                ["EmailDkim:WrappingKeyBase64"] = secret
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        await using var host = DkimHost(Initial);
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "dkim.example");
        var id = domain.GetProperty("id").GetGuid();
        var route = "/" + id + "/dkim";
        Assert.Equal(HttpStatusCode.Conflict, (await DomainPost(tenant, route, new { }, await Csrf(tenant))).StatusCode);
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(platform, route, new { }, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(tenant, route, new { }, null)).StatusCode);
        using var created = await DomainPost(tenant, route, new { }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var raw = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("envelope", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wrapping", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, raw);
        var key = JsonSerializer.Deserialize<JsonElement>(raw);
        Assert.Equal("pending", key.GetProperty("status").GetString());
        var keyId = key.GetProperty("id").GetGuid();
        Assert.Equal("s" + keyId.ToString("N") + "._domainkey.dkim.example", key.GetProperty("txtName").GetString());
        Assert.StartsWith("v=DKIM1;", key.GetProperty("txtValue").GetString());
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT envelope, wrapping_key_id FROM email_dkim_keys WHERE tenant_id=@tenant AND domain_id=@domain AND id=@id", db))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("domain", id);
            command.Parameters.AddWithValue("id", keyId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var envelope = reader.GetFieldValue<byte[]>(0);
            Assert.Equal(1, envelope[0]);
            using var protector = new Rystem.CommunicationServices.Infrastructures.Email.DkimKeyProtector(reader.GetString(1), Convert.FromBase64String(secret));
            var identity = new Rystem.CommunicationServices.Domains.Email.DkimKeyIdentity(tenantId, id, keyId, "dkim.example");
            var publicKey = new Rystem.CommunicationServices.Domains.Email.DkimPublicKey(identity, key.GetProperty("publicKey").GetString()!);
            using var rsa = protector.Open(new(publicKey, reader.GetString(1), envelope), identity);
            Assert.Equal(2048, rsa.KeySize);
        }
        await using var restart = DkimHost(null);
        using var fresh = Client(restart);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(fresh, tenantId, TenantReplacement)).StatusCode);
        var list = await fresh.GetFromJsonAsync<JsonElement>(DomainsPath + route);
        Assert.Equal(keyId, Assert.Single(list.EnumerateArray()).GetProperty("id").GetGuid());
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Created, (await DomainPost(fresh, route, new { }, await Csrf(fresh))).StatusCode);
        var blocked = await DomainPost(fresh, route, new { }, await Csrf(fresh));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), blocked.Headers.RetryAfter?.Delta);
        await using (var audit = new NpgsqlCommand("SELECT count(*) FROM email_dkim_audit WHERE tenant_id=@tenant AND domain_id=@domain AND action='dkim.created'", db))
        {
            audit.Parameters.AddWithValue("tenant", tenantId);
            audit.Parameters.AddWithValue("domain", id);
            Assert.Equal(3L, (long)(await audit.ExecuteScalarAsync())!);
        }
        await using (var reset = new NpgsqlCommand("UPDATE email_dkim_creation_windows SET started_at=now()-interval '61 seconds' WHERE tenant_id=@tenant", db))
        {
            reset.Parameters.AddWithValue("tenant", tenantId);
            await reset.ExecuteNonQueryAsync();
        }
        var adminId = await CurrentAdminId(fresh);
        long version;
        await using (var command = new NpgsqlCommand("SELECT version FROM administrators WHERE tenant_id=@tenant AND id=@id", db))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("id", adminId);
            version = (long)(await command.ExecuteScalarAsync())!;
        }
        var actor = new Rystem.CommunicationServices.Business.Administration.MembershipActor(tenantId, adminId, version);
        var store = restart.Services.GetRequiredService<Rystem.CommunicationServices.Business.Email.IDkimKeyStore>();
        var (status, snapshot, _) = await store.BeginAsync(actor, id, CancellationToken.None);
        Assert.Equal(Rystem.CommunicationServices.Business.Email.DomainStatus.Success, status);
        Assert.NotNull(snapshot);
        var generator = restart.Services.GetRequiredService<Rystem.CommunicationServices.Business.Email.IDkimKeyGenerator>();
        var material = generator.Generate(new(tenantId, id, Guid.NewGuid(), "dkim.example"));
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(fresh, "/" + id + "/release", new { }, await Csrf(fresh))).StatusCode);
        Assert.Equal(Rystem.CommunicationServices.Business.Email.DomainStatus.Conflict,
            (await store.CompleteAsync(actor, snapshot!, material, CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await fresh.GetAsync(DomainsPath + route)).StatusCode);
        var replacement = await RegisterDomain(fresh, "dkim.example");
        Assert.Empty((await fresh.GetFromJsonAsync<JsonElement>(DomainsPath + "/" + replacement.GetProperty("id").GetGuid() + "/dkim")).EnumerateArray());
    }

    [Fact]
    public async Task Dkim_selector_publication_is_bounded_fresh_and_not_activation()
    {
        var dns = new TestDns();
        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "test-kek",
                ["EmailDkim:WrappingKeyBase64"] = secret
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "selector.example");
        var id = domain.GetProperty("id").GetGuid();
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        var route = "/" + id + "/dkim";
        using var created = await DomainPost(tenant, route, new { }, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var key = await created.Content.ReadFromJsonAsync<JsonElement>();
        var keyId = key.GetProperty("id").GetGuid();
        var verify = route + "/" + keyId + "/verify";
        var owner = key.GetProperty("txtName").GetString()!;
        var value = key.GetProperty("txtValue").GetString()!;
        async Task<JsonElement> ReadKey() => Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + route)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(platform, verify, new { }, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(tenant, verify, new { }, null)).StatusCode);
        Assert.Equal(1, dns.Calls);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        dns.Records[owner] = [value, value];
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        dns.Records[owner] = [value];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        var published = await ReadKey();
        Assert.Equal("pending", published.GetProperty("status").GetString());
        Assert.True(published.GetProperty("publicationVerified").GetBoolean());
        dns.Unavailable = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(published.GetProperty("publicationVerifiedUntil").GetString(), (await ReadKey()).GetProperty("publicationVerifiedUntil").GetString());
        dns.Unavailable = false;
        dns.Records[owner] = ["v=DKIM1; p="];
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        Assert.False((await ReadKey()).GetProperty("publicationVerified").GetBoolean());
        dns.Records[owner] = [value];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using (var expire = new NpgsqlCommand("UPDATE email_dkim_keys SET publication_verified_until=now()-interval '1 second' WHERE id=@id", db))
        {
            expire.Parameters.AddWithValue("id", keyId);
            await expire.ExecuteNonQueryAsync();
        }
        Assert.False((await ReadKey()).GetProperty("publicationVerified").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        Assert.False((await ReadKey()).GetProperty("publicationVerified").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DomainPost(tenant, verify, new { }, await Csrf(tenant))).StatusCode);
        Assert.Equal(10, dns.Calls);
        await using var audit = new NpgsqlCommand("SELECT count(*) FROM email_dkim_audit WHERE tenant_id=@tenant AND key_id=@key AND action='dkim.publication_verified'", db);
        audit.Parameters.AddWithValue("tenant", tenantId);
        audit.Parameters.AddWithValue("key", keyId);
        Assert.Equal(4L, (long)(await audit.ExecuteScalarAsync())!);

        await using var restart = MakeFactory(null).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "test-kek",
                ["EmailDkim:WrappingKeyBase64"] = secret
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        using var fresh = Client(restart);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(fresh, tenantId, TenantReplacement)).StatusCode);
        Assert.True(Assert.Single((await fresh.GetFromJsonAsync<JsonElement>(DomainsPath + route)).EnumerateArray())
            .GetProperty("publicationVerified").GetBoolean());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await DomainPost(fresh, verify, new { }, await Csrf(fresh))).StatusCode);
        await using (var reset = new NpgsqlCommand("UPDATE email_domain_query_windows SET started_at=now()-interval '61 seconds' WHERE tenant_id=@tenant", db))
        {
            reset.Parameters.AddWithValue("tenant", tenantId);
            await reset.ExecuteNonQueryAsync();
        }
        var adminId = await CurrentAdminId(fresh);
        long version;
        await using (var command = new NpgsqlCommand("SELECT version FROM administrators WHERE tenant_id=@tenant AND id=@id", db))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("id", adminId);
            version = (long)(await command.ExecuteScalarAsync())!;
        }
        var actor = new Rystem.CommunicationServices.Business.Administration.MembershipActor(tenantId, adminId, version);
        var store = restart.Services.GetRequiredService<Rystem.CommunicationServices.Business.Email.IDkimKeyStore>();
        var (_, older) = await store.BeginPublicationAsync(actor, id, keyId, CancellationToken.None);
        var (_, newer) = await store.BeginPublicationAsync(actor, id, keyId, CancellationToken.None);
        Assert.NotNull(older);
        Assert.NotNull(newer);
        var matched = Rystem.CommunicationServices.Business.Email.DkimPublicationOutcome.Verified;
        var conflict = Rystem.CommunicationServices.Business.Email.DomainStatus.Conflict;
        Assert.Equal(conflict, (await store.CompletePublicationAsync(actor, older!, matched, CancellationToken.None)).Status);
        Assert.Equal(Rystem.CommunicationServices.Business.Email.DomainStatus.Success,
            (await store.CompletePublicationAsync(actor, newer!, matched, CancellationToken.None)).Status);
        Assert.Equal(conflict, (await store.CompletePublicationAsync(actor, newer!, matched, CancellationToken.None)).Status);
        var (_, stale) = await store.BeginPublicationAsync(actor, id, keyId, CancellationToken.None);
        Assert.NotNull(stale);
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(fresh, "/" + id + "/release", new { }, await Csrf(fresh))).StatusCode);
        Assert.Equal(conflict, (await store.CompletePublicationAsync(actor, stale!, matched, CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await fresh.GetAsync(DomainsPath + route)).StatusCode);
        Assert.Equal(5L, (long)(await audit.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Dkim_activation_rotation_and_revocation_are_fenced_and_irreversible()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "test-kek",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "rotation.example");
        var id = domain.GetProperty("id").GetGuid();
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, await Csrf(tenant))).StatusCode);
        var route = "/" + id + "/dkim";
        var csrf = await Csrf(tenant);
        async Task<Guid> Create()
        {
            using var response = await DomainPost(tenant, route, new { }, csrf);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var key = await response.Content.ReadFromJsonAsync<JsonElement>();
            dns.Records[key.GetProperty("txtName").GetString()!] = [key.GetProperty("txtValue").GetString()!];
            return key.GetProperty("id").GetGuid();
        }
        async Task<HttpStatusCode> Activate(Guid key, Guid? expected) =>
            (await DomainPost(tenant, route + "/" + key + "/activate", new { expectedActiveKeyId = expected }, csrf)).StatusCode;
        async Task<HttpStatusCode> Verify(Guid key) =>
            (await DomainPost(tenant, route + "/" + key + "/verify", new { }, csrf)).StatusCode;
        async Task<HttpStatusCode> Revoke(Guid key) =>
            (await DomainPost(tenant, route + "/" + key + "/revoke", new { }, csrf)).StatusCode;
        async Task<Dictionary<Guid, string>> States() => (await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + route))
            .EnumerateArray().ToDictionary(k => k.GetProperty("id").GetGuid(), k => k.GetProperty("status").GetString()!);

        var first = await Create();
        var second = await Create();
        var third = await Create();
        Assert.Equal(HttpStatusCode.Conflict, await Activate(first, null));
        Assert.Equal(HttpStatusCode.OK, await Verify(first));
        Assert.Equal(HttpStatusCode.OK, await Verify(second));
        Assert.Equal(HttpStatusCode.OK, await Verify(third));
        Assert.Equal(HttpStatusCode.NotFound, (await DomainPost(platform, route + "/" + first + "/activate",
            new { expectedActiveKeyId = (Guid?)null }, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DomainPost(tenant, route + "/" + first + "/activate",
            new { expectedActiveKeyId = (Guid?)null }, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await Activate(first, null));
        Assert.Equal(HttpStatusCode.Conflict, await Activate(second, null));
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using (var expire = new NpgsqlCommand("UPDATE email_dkim_keys SET publication_verified_until=now()-interval '1 second' WHERE id=@id", db))
        {
            expire.Parameters.AddWithValue("id", second);
            await expire.ExecuteNonQueryAsync();
        }
        Assert.Equal(HttpStatusCode.Conflict, await Activate(second, first));
        Assert.Equal("active", (await States())[first]); // failed rotation must not retire the previous key
        Assert.Equal(HttpStatusCode.OK, await Verify(second));
        var rotations = await Task.WhenAll(Activate(second, first), Activate(third, first));
        Assert.Single(rotations, status => status == HttpStatusCode.NoContent);
        Assert.Single(rotations, status => status == HttpStatusCode.Conflict);
        var states = await States();
        var active = Assert.Single(states, pair => pair.Value == "active").Key;
        Assert.Equal("retiring", states[first]);
        var loser = active == second ? third : second;
        await using (var duplicate = new NpgsqlCommand("UPDATE email_dkim_keys SET lifecycle_state='active', publication_version=publication_version+1 WHERE id=@id", db))
        {
            duplicate.Parameters.AddWithValue("id", loser);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await Assert.ThrowsAsync<PostgresException>(() => duplicate.ExecuteNonQueryAsync())).SqlState);
        }
        Assert.Equal(HttpStatusCode.Conflict, await Activate(first, active));
        Assert.Equal(HttpStatusCode.NoContent, await Revoke(first));
        Assert.Equal(HttpStatusCode.NoContent, await Revoke(first));
        Assert.Equal(HttpStatusCode.Conflict, await Verify(first));
        Assert.Equal(HttpStatusCode.Conflict, await Activate(first, active));
        await using (var resurrect = new NpgsqlCommand("UPDATE email_dkim_keys SET lifecycle_state='pending', publication_version=publication_version+1 WHERE id=@id", db))
        {
            resurrect.Parameters.AddWithValue("id", first);
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await Assert.ThrowsAsync<PostgresException>(() => resurrect.ExecuteNonQueryAsync())).SqlState);
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dns.BeforeReply = async ct =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(ct);
        };
        var inFlight = Verify(loser);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.NoContent, await Revoke(loser));
        }
        finally { resume.TrySetResult(); }
        Assert.Equal(HttpStatusCode.Conflict, await inFlight);
        dns.BeforeReply = null;
        Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, "/" + id + "/enabled", new { enabled = false }, csrf)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await Revoke(active));
        Assert.DoesNotContain(await States(), pair => pair.Value == "active");
        Assert.Equal("revoked", (await States())[first]);
        await using var audit = new NpgsqlCommand("SELECT count(*) FROM email_dkim_audit WHERE tenant_id=@tenant AND action IN ('dkim.activated','dkim.retiring','dkim.revoked')", db);
        audit.Parameters.AddWithValue("tenant", tenantId);
        Assert.Equal(6L, (long)(await audit.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Signing_capability_reads_only_current_key_and_rechecks_versions()
    {
        var dns = new TestDns();
        var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "test-kek",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(secret)
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "signing.example");
        var id = domain.GetProperty("id").GetGuid();
        var csrf = await Csrf(tenant);
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, csrf)).StatusCode);
        var route = "/" + id + "/dkim";
        var created = await DomainPost(tenant, route, new { }, csrf);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var key = await created.Content.ReadFromJsonAsync<JsonElement>();
        var keyId = key.GetProperty("id").GetGuid();
        dns.Records[key.GetProperty("txtName").GetString()!] = [key.GetProperty("txtValue").GetString()!];
        await using var owner = new NpgsqlConnection(ScopedConnection);
        await owner.OpenAsync();
        var role = "sign_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var setup = new NpgsqlCommand($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};", owner))
            await setup.ExecuteNonQueryAsync();
        try
        {
            await using (var grant = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION rystem_dkim_signing_snapshot(uuid,uuid), rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint) TO {role}", owner))
                await grant.ExecuteNonQueryAsync();
            var scoped = new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password }.ConnectionString;
            await using var db = new NpgsqlConnection(scoped);
            await db.OpenAsync();
            await using var authSource = NpgsqlDataSource.Create(ScopedConnection);
            await using var tenantDatabase = new Rystem.CommunicationServices.Infrastructures.Administration.TenantDatabase(authSource, null);
            await using var store = new Rystem.CommunicationServices.Infrastructures.Email.PostgresDkimSigningStore(scoped);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadAsync(tenantId, id, CancellationToken.None));
            await store.ValidateAsync(authSource, tenantDatabase, CancellationToken.None);
            await using (var grant = new NpgsqlCommand($"GRANT SELECT(envelope) ON email_dkim_keys TO {role}", owner))
                await grant.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ValidateAsync(authSource, tenantDatabase, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadAsync(tenantId, id, CancellationToken.None));
            await using (var revoke = new NpgsqlCommand($"REVOKE SELECT(envelope) ON email_dkim_keys FROM {role}", owner))
                await revoke.ExecuteNonQueryAsync();
            await store.ValidateAsync(authSource, tenantDatabase, CancellationToken.None);
            await using (var denied = new NpgsqlCommand("SELECT envelope FROM email_dkim_keys", db))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            await using (var denied = new NpgsqlCommand("SELECT * FROM rystem_dns_claim()", db))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            Assert.Null(await store.ReadAsync(tenantId, id, CancellationToken.None));
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, route + "/" + keyId + "/verify", new { }, csrf)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, route + "/" + keyId + "/activate", new { expectedActiveKeyId = (Guid?)null }, csrf)).StatusCode);
            Assert.Null(await store.ReadAsync(Guid.NewGuid(), id, CancellationToken.None));
            var snapshot = await store.ReadAsync(tenantId, id, CancellationToken.None);
            Assert.NotNull(snapshot);
            Assert.Equal(keyId, snapshot.Key.PublicKey.Identity.KeyId);
            Assert.True(await store.IsCurrentAsync(snapshot, CancellationToken.None));
            using var protector = new Rystem.CommunicationServices.Infrastructures.Email.DkimKeyProtector("test-kek", secret);
            var signer = new Rystem.CommunicationServices.Infrastructures.Email.CurrentDkimSigner(store,
                new Rystem.CommunicationServices.Infrastructures.Email.DkimMimeSigner(protector),
                new Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy(true));
            var mime = System.Text.Encoding.ASCII.GetBytes("From: sender@signing.example\r\nTo: recipient@example.org\r\nSubject: fixture\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n\r\nfixture\r\n");
            Assert.NotNull(await signer.TrySignAsync(tenantId, id, "sender@signing.example", mime, CancellationToken.None));
            // Renewing a live domain proof is not an authorization change (002-FR-010).
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, csrf)).StatusCode);
            Assert.True(await store.IsCurrentAsync(snapshot, CancellationToken.None));
            Assert.NotNull(await signer.TrySignAsync(tenantId, id, "sender@signing.example", mime, CancellationToken.None));
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, route + "/" + keyId + "/verify", new { }, csrf)).StatusCode);
            var next = await store.ReadAsync(tenantId, id, CancellationToken.None);
            Assert.NotNull(next);
            await using (var expire = new NpgsqlCommand("UPDATE email_dkim_keys SET publication_verified_until=clock_timestamp()-interval '1 second' WHERE id=@id", owner))
            {
                expire.Parameters.AddWithValue("id", keyId);
                await expire.ExecuteNonQueryAsync();
            }
            Assert.False(await store.IsCurrentAsync(next, CancellationToken.None));
            Assert.Null(await store.ReadAsync(tenantId, id, CancellationToken.None));
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, route + "/" + keyId + "/verify", new { }, csrf)).StatusCode);
            next = await store.ReadAsync(tenantId, id, CancellationToken.None);
            Assert.NotNull(next);
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, "/" + id + "/enabled", new { enabled = false }, csrf)).StatusCode);
            Assert.False(await store.IsCurrentAsync(next, CancellationToken.None));
            Assert.Null(await store.ReadAsync(tenantId, id, CancellationToken.None));
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, route + "/" + keyId + "/revoke", new { }, csrf)).StatusCode);
            Assert.False(await store.IsCurrentAsync(next, CancellationToken.None));
            Assert.Null(await store.ReadAsync(tenantId, id, CancellationToken.None));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP OWNED BY {role}; DROP ROLE {role}", owner);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Active_selector_refresh_recovers_leases_and_fences_revocation()
    {
        var dns = new TestDns();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "test-kek",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            }));
            builder.ConfigureServices(services => services.AddSingleton<Rystem.CommunicationServices.Business.Email.IDomainDns>(dns));
        });
        using var platform = Client(host);
        using var tenant = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);
        var domain = await RegisterDomain(tenant, "refresh-dkim.example");
        var id = domain.GetProperty("id").GetGuid();
        var csrf = await Csrf(tenant);
        dns.Records[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, csrf)).StatusCode);
        var route = "/" + id + "/dkim";
        var response = await DomainPost(tenant, route, new { }, csrf);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var key = await response.Content.ReadFromJsonAsync<JsonElement>();
        var keyId = key.GetProperty("id").GetGuid();
        var keyRoute = route + "/" + keyId;
        dns.Records[key.GetProperty("txtName").GetString()!] = [key.GetProperty("txtValue").GetString()!];
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        var role = "dkim_refresh_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var setup = new NpgsqlCommand($"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT EXECUTE ON FUNCTION rystem_dns_claim(), rystem_dns_complete(uuid,uuid,uuid,bigint,integer),
                rystem_dns_dkim_claim(), rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[]) TO {role};
            """, db))
            await setup.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password }.ConnectionString;
            await using var worker = new NpgsqlConnection(scoped);
            await worker.OpenAsync();
            await using var authSource = NpgsqlDataSource.Create(ScopedConnection);
            await using var tenantDatabase = new Rystem.CommunicationServices.Infrastructures.Administration.TenantDatabase(authSource, null);
            await using var store = new Rystem.CommunicationServices.Infrastructures.Email.PostgresDnsRefreshStore(scoped);
            await store.ValidateAsync(authSource, tenantDatabase, CancellationToken.None);
            await using (var denied = new NpgsqlCommand("SELECT envelope FROM email_dkim_keys", worker))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            await using (var denied = new NpgsqlCommand("SELECT * FROM rystem_dkim_signing_snapshot(NULL,NULL)", worker))
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
            async Task<(long Domain, long Version)?> Claim()
            {
                await using var command = new NpgsqlCommand("SELECT * FROM rystem_dns_dkim_claim()", worker);
                await using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) return null;
                Assert.Equal(tenantId, reader.GetGuid(0));
                Assert.Equal(id, reader.GetGuid(1));
                Assert.Equal(keyId, reader.GetGuid(2));
                return (reader.GetInt64(5), reader.GetInt64(6));
            }
            async Task<bool> Complete((long Domain, long Version) lease, int outcome)
            {
                await using var cmd = new NpgsqlCommand("SELECT rystem_dns_dkim_complete(@tenant,@domain,@key,@dv,@pv,@outcome)", worker);
                cmd.Parameters.AddWithValue("tenant", tenantId);
                cmd.Parameters.AddWithValue("domain", id);
                cmd.Parameters.AddWithValue("key", keyId);
                cmd.Parameters.AddWithValue("dv", lease.Domain);
                cmd.Parameters.AddWithValue("pv", lease.Version);
                cmd.Parameters.AddWithValue("outcome", outcome);
                return (bool)(await cmd.ExecuteScalarAsync())!;
            }
            async Task<bool> Verified() => Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + route)).EnumerateArray()).GetProperty("publicationVerified").GetBoolean();
            Assert.Null(await Claim());
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, keyRoute + "/verify", new { }, csrf)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, keyRoute + "/activate", new { expectedActiveKeyId = (Guid?)null }, csrf)).StatusCode);
            await using (var cap = new NpgsqlCommand("UPDATE email_dns_global_budget SET manual_attempts=0,worker_attempts=90,started_at=now() WHERE singleton", db))
                await cap.ExecuteNonQueryAsync();
            Assert.Null(await Claim());
            await using (var cap = new NpgsqlCommand("UPDATE email_dns_global_budget SET worker_attempts=0 WHERE singleton", db))
                await cap.ExecuteNonQueryAsync();
            var original = (await Claim())!.Value;
            Assert.Null(await Claim());
            await using (var expire = new NpgsqlCommand("UPDATE email_dkim_keys SET refresh_lease_until=now()-interval '1 second' WHERE id=@id", db))
            {
                expire.Parameters.AddWithValue("id", keyId);
                await expire.ExecuteNonQueryAsync();
            }
            var recovered = (await Claim())!.Value;
            Assert.NotEqual(original.Version, recovered.Version);
            Assert.False(await Complete(original, 1));
            Assert.True(await Complete(recovered, 1));
            Assert.False(await Complete(recovered, 1));
            Assert.True(await Verified());
            Assert.Null(await Claim());
            async Task ForceDue()
            {
                await using var due = new NpgsqlCommand("UPDATE email_dkim_keys SET refresh_next_at=now()-interval '1 second' WHERE id=@id", db);
                due.Parameters.AddWithValue("id", keyId);
                await due.ExecuteNonQueryAsync();
            }
            var service = new Rystem.CommunicationServices.Business.Email.DkimRefreshService(store, dns,
                new Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy(true));
            await ForceDue();
            dns.Unavailable = true;
            var before = Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + route)).EnumerateArray()).GetProperty("publicationVerifiedUntil").GetString();
            Assert.True(await service.RunOnceAsync(CancellationToken.None));
            Assert.Equal(before, Assert.Single((await tenant.GetFromJsonAsync<JsonElement>(DomainsPath + route)).EnumerateArray()).GetProperty("publicationVerifiedUntil").GetString());
            dns.Unavailable = false;
            Assert.False(await service.RunOnceAsync(CancellationToken.None));
            Assert.Equal(HttpStatusCode.OK, (await DomainPost(tenant, "/" + id + "/verify", new { }, csrf)).StatusCode);
            Assert.False(await Verified());
            var changed = (await Claim())!.Value;
            Assert.True(await Complete(changed, 0));
            Assert.False(await Verified());
            Assert.Null(await Claim());
            await using (var due = new NpgsqlCommand("UPDATE email_dkim_keys SET refresh_next_at=now()-interval '1 second' WHERE id=@id", db))
            {
                due.Parameters.AddWithValue("id", keyId);
                await due.ExecuteNonQueryAsync();
            }
            var stale = (await Claim())!.Value;
            Assert.Equal(HttpStatusCode.NoContent, (await DomainPost(tenant, keyRoute + "/revoke", new { }, csrf)).StatusCode);
            Assert.False(await Complete(stale, 1));
            Assert.Null(await Claim());
            await using var audit = new NpgsqlCommand("SELECT count(*) FROM email_dkim_audit WHERE key_id=@key AND actor_administrator_id IS NULL", db);
            audit.Parameters.AddWithValue("key", keyId);
            Assert.Equal(3L, (long)(await audit.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP OWNED BY {role}; DROP ROLE {role}", db);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
