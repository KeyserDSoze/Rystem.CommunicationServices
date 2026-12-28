using System.Security.Cryptography;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>One organization with a signing domain, the restricted database roles of the delivery pipeline and
/// the real composer, signer and store. Only the relay is a test double.</summary>
internal sealed class DeliveryLab : IAsyncDisposable
{
    public const string WorkerFunctions = "rystem_delivery_claim(integer[]), rystem_delivery_route(uuid,uuid,uuid,uuid), "
        + "rystem_delivery_begin(uuid,uuid,uuid,uuid,uuid,bigint,bigint,bigint), "
        + "rystem_delivery_complete(uuid,uuid,uuid,uuid,integer[],integer[],integer[],text[],text,double precision), "
        + "rystem_delivery_release(uuid,uuid,uuid,uuid,double precision), rystem_delivery_content(uuid,uuid,uuid,uuid), "
        + "rystem_delivery_return_path(uuid,uuid,uuid,uuid), rystem_delivery_unsubscribe(uuid,uuid,uuid,uuid), "
        + "rystem_delivery_backlog(integer[]), rystem_delivery_sending_announce(integer), "
        + "rystem_delivery_attachments(uuid,uuid,uuid,uuid), rystem_delivery_scan_record(uuid,uuid,uuid,uuid,uuid,boolean)";
    public const string HostFunctions = WorkerFunctions + ", rystem_delivery_reserve(uuid,uuid,uuid,uuid,text,text[]), "
        + "rystem_delivery_finish(uuid,uuid,uuid,uuid,text,boolean), rystem_delivery_heartbeat(text,text[],integer[]), "
        + "rystem_delivery_preflight_claim(text,text[]), rystem_delivery_preflight_complete(text,uuid,bigint,bigint,jsonb), "
        + "rystem_delivery_direct_ready(text,text[])";
    public const string EnqueueFunctions = "rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), "
        + "rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[])";
    public const string RelayPassword = "synthetic-relay-password";
    private readonly List<string> roles = [];
    private readonly List<IAsyncDisposable> stores = [];
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly DomainAdmissionPolicy policy = new(allowTestDomains: true);
    private DkimKeyProtector dkim = null!;
    private NpgsqlDataSource source = null!;
    private TenantDatabase database = null!;
    private string schema = "";
    private string scoped = "";
    private EmailOutboxService outbox = null!;
    private PostgresApiKeySendAuthorizationStore authorization = null!;
    private CurrentDkimSigner signer = null!;
    private PostgresDkimSigningStore signing = null!;
    private Guid apiKey;

    public Guid TenantId { get; } = Guid.NewGuid();
    public Guid AdminId { get; } = Guid.NewGuid();
    public Guid SenderId { get; } = Guid.NewGuid();
    public Guid DomainId { get; } = Guid.NewGuid();
    public Guid DkimKeyId { get; } = Guid.NewGuid();
    public MembershipActor Actor => new(TenantId, AdminId, 0);
    /// <summary>The public one-click side, over the enqueue capability.</summary>
    public UnsubscribeService Unsubscribe { get; private set; } = null!;
    public byte[] WrappingKey { get; } = RandomNumberGenerator.GetBytes(32);
    public TransportCredentialProtector Credentials { get; } =
        new("relay-test-v1", Enumerable.Range(64, 32).Select(x => (byte)x).ToArray());
    /// <summary>The text of the messages submitted from now on.</summary>
    public string Body { get; set; } = "Body";
    public PostgresDeliveryStore Store { get; private set; } = null!;
    public PostgresDeliveryStore SecondStore { get; private set; } = null!;
    public PostgresApiKeyStore Keys { get; private set; } = null!;
    public Guid ApiKey => apiKey;
    public string WorkerConnection { get; private set; } = "";
    public string SigningConnection { get; private set; } = "";
    public string ScopedConnection => scoped;
    public DomainAdmissionPolicy Policy => policy;
    public TenantDatabase Database => database;
    public NpgsqlDataSource Source => source;

    public static async Task<DeliveryLab> CreateAsync(string scopedConnection, string schema, TransportKind? selected = TransportKind.PlatformRelay)
    {
        var lab = new DeliveryLab { scoped = scopedConnection, schema = schema };
        await lab.InitializeAsync(selected);
        return lab;
    }

    private async Task InitializeAsync(TransportKind? selected)
    {
        source = NpgsqlDataSource.Create(scoped);
        await new PostgresAdministratorStore(source).MigrateAsync();
        database = new TenantDatabase(source, null);
        dkim = new DkimKeyProtector("synthetic", WrappingKey);
        var key = dkim.Generate(new DkimKeyIdentity(TenantId, DomainId, DkimKeyId, "mail.test"));
        await ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{TenantId}','Synthetic');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{TenantId}','{AdminId}','delivery','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{TenantId}','{DomainId}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{TenantId}','{SenderId}','{DomainId}','sender@mail.test');
            """);
        await using (var insert = source.CreateCommand("""
            INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                publication_version,publication_verified_until,publication_domain_version)
            VALUES (@tenant,@domain,@key,@public,@wrapping,@envelope,'active',0,clock_timestamp()+interval '1 hour',0)
            """))
        {
            insert.Parameters.AddWithValue("tenant", TenantId);
            insert.Parameters.AddWithValue("domain", DomainId);
            insert.Parameters.AddWithValue("key", DkimKeyId);
            insert.Parameters.AddWithValue("public", key.PublicKey.PublicKey);
            insert.Parameters.AddWithValue("wrapping", key.WrappingKeyId);
            insert.Parameters.AddWithValue("envelope", key.Envelope);
            await insert.ExecuteNonQueryAsync();
        }
        if (selected is { } kind) await SelectAsync(kind);
        Keys = new PostgresApiKeyStore(database, policy);
        apiKey = (await Keys.IssueAsync(Actor, "Delivery", 30, [new("email.send", GrantTarget.Sender, SenderId)], Ct)).Key!.Id;

        var sendRole = await RoleAsync("rystem_api_key_send_snapshot(uuid,uuid,uuid), rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)");
        var enqueueRole = await RoleAsync(EnqueueFunctions);
        WorkerConnection = await RoleAsync(WorkerFunctions);
        var signingRole = await RoleAsync("rystem_dkim_signing_snapshot(uuid,uuid), rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint)");

        authorization = Track(new PostgresApiKeySendAuthorizationStore(sendRole));
        var enqueue = Track(new PostgresEmailOutboxStore(enqueueRole));
        Store = Track(new PostgresDeliveryStore(WorkerConnection));
        SecondStore = Track(new PostgresDeliveryStore(WorkerConnection));
        SigningConnection = signingRole;
        signing = Track(new PostgresDkimSigningStore(signingRole));
        await authorization.ValidateAsync(source, database, Ct);
        await enqueue.ValidateAsync(source, database, Ct);
        await Store.ValidateAsync(source, database, Ct);
        await SecondStore.ValidateAsync(source, database, Ct);
        await signing.ValidateAsync(source, database, Ct);
        outbox = new EmailOutboxService(enqueue, policy, enqueue);
        Unsubscribe = new UnsubscribeService(enqueue);
        signer = new CurrentDkimSigner(signing, new DkimMimeSigner(dkim), policy);
    }

    private T Track<T>(T store) where T : IAsyncDisposable
    {
        stores.Add(store);
        return store;
    }

    public async Task<string> RoleAsync(string functions)
    {
        var role = "delivery_" + Guid.NewGuid().ToString("N");
        roles.Add(role);
        await ExecuteAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT EXECUTE ON FUNCTION {functions} TO {role};
            """);
        return new NpgsqlConnectionStringBuilder(scoped) { Username = role, Password = password }.ConnectionString;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = source.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull or null ? default! : (T)value;
    }

    /// <summary>What happens when a claim commits: the row has reached the client by then, when it is large.</summary>
    public Task AtClaimCommitAsync(string plpgsql) => ExecuteAsync($"""
        CREATE OR REPLACE FUNCTION at_claim_commit() RETURNS trigger LANGUAGE plpgsql AS
            $trigger$ BEGIN {plpgsql}; RETURN NULL; END $trigger$;
        REVOKE ALL ON FUNCTION at_claim_commit() FROM PUBLIC;
        DROP TRIGGER IF EXISTS at_claim_commit ON email_outbox_deliveries;
        CREATE CONSTRAINT TRIGGER at_claim_commit AFTER UPDATE ON email_outbox_deliveries DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW WHEN (NEW.state = 'leased') EXECUTE FUNCTION at_claim_commit();
        """);

    public Task SelectAsync(TransportKind kind) => ExecuteAsync($"""
        INSERT INTO email_transport_configurations(tenant_id,selected_kind,relay_host,relay_port,relay_tls,relay_username,
            relay_secret,relay_key_id,relay_credential_revision)
        SELECT '{TenantId}',{(int)kind},NULL,NULL,NULL,NULL,NULL,NULL,NULL WHERE {(int)kind}<>2
        ON CONFLICT (tenant_id) DO UPDATE SET selected_kind={(int)kind}, revision=email_transport_configurations.revision+1
        """);

    /// <summary>Saves the organization's own relay with an encrypted password and selects it.</summary>
    public async Task SaveTenantRelayAsync(int port, string host = "localhost")
    {
        var secret = Credentials.Protect(new(TenantId, 1, host, port, RelayTlsMode.StartTls, "tenant-user"), RelayPassword);
        await using var command = source.CreateCommand("""
            INSERT INTO email_transport_configurations(tenant_id,selected_kind,relay_host,relay_port,relay_tls,relay_username,
                relay_secret,relay_key_id,relay_credential_revision)
            VALUES (@tenant,2,@host,@port,1,'tenant-user',@secret,@key,1)
            ON CONFLICT (tenant_id) DO UPDATE SET selected_kind=2,relay_host=@host,relay_port=@port,relay_tls=1,
                relay_username='tenant-user',relay_secret=@secret,relay_key_id=@key,relay_credential_revision=1,
                revision=email_transport_configurations.revision+1
            """);
        command.Parameters.AddWithValue("tenant", TenantId);
        command.Parameters.AddWithValue("host", host);
        command.Parameters.AddWithValue("port", port);
        command.Parameters.AddWithValue("secret", secret.Envelope);
        command.Parameters.AddWithValue("key", secret.KeyId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task SavePlatformRelayAsync(int port)
    {
        var secret = Credentials.Protect(new(RelayCredentialContext.Platform, 1, "localhost", port, RelayTlsMode.StartTls,
            "platform-user"), RelayPassword);
        await using var command = source.CreateCommand("""
            INSERT INTO email_platform_relay(relay_host,relay_port,relay_tls,relay_username,relay_secret,relay_key_id,
                relay_credential_revision,return_path_mode,revision)
            VALUES ('localhost',@port,1,'platform-user',@secret,@key,1,1,1)
            """);
        command.Parameters.AddWithValue("port", port);
        command.Parameters.AddWithValue("secret", secret.Envelope);
        command.Parameters.AddWithValue("key", secret.KeyId);
        await command.ExecuteNonQueryAsync();
    }

    public Task<OutboxEnqueueResult> SubmitAsync(string idempotency, params string[] recipients) =>
        SubmitAsync(idempotency, (UnsubscribeRequest?)null, recipients);

    public async Task<OutboxEnqueueResult> SubmitAsync(string idempotency, UnsubscribeRequest? unsubscribe, params string[] recipients)
    {
        var fence = (await new ApiKeySendAuthorizationService(authorization, policy).AuthorizeAsync(
            new AuthenticatedApiKey(TenantId, apiKey, DateTimeOffset.UtcNow.AddDays(1)), SenderId, "sender@mail.test", Ct))!;
        return await outbox.EnqueueAsync(fence, EmailSubmission.TryCreate(SenderId, fence.Address,
            recipients.Length == 0 ? ["first@example.org"] : recipients, "Subject", Body, null, idempotency,
            unsubscribe: unsubscribe)!, Ct);
    }

    public async Task<Guid> EnqueueAsync(string idempotency, params string[] recipients)
    {
        var result = await SubmitAsync(idempotency, recipients);
        Assert.Equal(OutboxEnqueueStatus.Enqueued, result.Status);
        return result.MessageId!.Value;
    }

    public DeliveryService Service(IDeliveryTransport transport, IOutboxDkimSigner? signing = null, TimeProvider? clock = null,
        TimeSpan? roomBudget = null) =>
        new(Store, new MimeKitEmailComposer(policy), signing ?? signer, transport, policy, clock ?? TimeProvider.System,
            Credentials, new RelayDestinationRules(true, true), () => 0.5, roomBudget: roomBudget);

    /// <summary>Another organization with its own domain, sender and key, delivering through the platform relay.</summary>
    public async Task<Organization> AddOrganizationAsync(string domain)
    {
        var (tenant, admin, domainId, sender, keyId) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var key = dkim.Generate(new DkimKeyIdentity(tenant, domainId, keyId, domain));
        await ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','{domain}');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','{domain}','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domainId}','{domain}',repeat('y',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domainId}','sender@{domain}');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
            """);
        await using (var insert = source.CreateCommand("""
            INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                publication_version,publication_verified_until,publication_domain_version)
            VALUES (@tenant,@domain,@key,@public,@wrapping,@envelope,'active',0,clock_timestamp()+interval '1 hour',0)
            """))
        {
            insert.Parameters.AddWithValue("tenant", tenant);
            insert.Parameters.AddWithValue("domain", domainId);
            insert.Parameters.AddWithValue("key", keyId);
            insert.Parameters.AddWithValue("public", key.PublicKey.PublicKey);
            insert.Parameters.AddWithValue("wrapping", key.WrappingKeyId);
            insert.Parameters.AddWithValue("envelope", key.Envelope);
            await insert.ExecuteNonQueryAsync();
        }
        var issued = await Keys.IssueAsync(new(tenant, admin, 0), "Delivery", 30,
            [new("email.send", GrantTarget.Sender, sender)], Ct);
        return new(this, tenant, sender, issued.Key!.Id, "sender@" + domain);
    }

    public sealed record Organization(DeliveryLab Lab, Guid TenantId, Guid SenderId, Guid ApiKey, string Address)
    {
        public async Task<Guid> EnqueueAsync(string idempotency, params string[] recipients)
        {
            var fence = (await new ApiKeySendAuthorizationService(Lab.authorization, Lab.policy).AuthorizeAsync(
                new AuthenticatedApiKey(TenantId, ApiKey, DateTimeOffset.UtcNow.AddDays(1)), SenderId, Address, Ct))!;
            var result = await Lab.outbox.EnqueueAsync(fence, EmailSubmission.TryCreate(SenderId, Address,
                recipients.Length == 0 ? ["first@example.org"] : recipients, "Subject", "Body", null, idempotency)!, Ct);
            Assert.Equal(OutboxEnqueueStatus.Enqueued, result.Status);
            return result.MessageId!.Value;
        }
    }

    public IOutboxDkimSigner Signer => signer;
    public CurrentDkimSigner CurrentSigner => signer;
    /// <summary>A signer that can write large messages into this spool.</summary>
    public CurrentDkimSigner SpooledSigner(OutboundSpool spool) => new(signing, new DkimMimeSigner(dkim), policy, spool);

    public async Task<DkimHandoffRevision> RevisionAsync() => new(TenantId, DomainId, DkimKeyId,
        await ScalarAsync<long>($"SELECT authorization_version FROM email_domains WHERE id='{DomainId}'"),
        await ScalarAsync<long>($"SELECT publication_version FROM email_dkim_keys WHERE id='{DkimKeyId}'"));

    /// <summary>The real transport against a fake relay configured as the deployment's relay.</summary>
    public static MailKitEmailTransport Transport(FakeSmtpPeer peer, string? dsnReturnPath = null) => new(
        new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls, "relay-user", "synthetic-password", dsnReturnPath),
        new SafeSocketConnector(new FakeHostResolver()), peer.Trust);

    public DeliveryService Deployment(FakeSmtpPeer peer, string? dsnReturnPath = null) => Service(Transport(peer, dsnReturnPath));

    public async Task<(string State, string? Failure, int Attempts)> MessageAsync(Guid message)
    {
        await using var command = source.CreateCommand($"SELECT state,failure_code,attempt_count FROM email_outbox WHERE id='{message}'");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2));
    }

    public async Task<(string State, int Attempts, string? Reason)> UnitAsync(Guid message)
    {
        await using var command = source.CreateCommand($"SELECT state,attempts,reason FROM email_outbox_deliveries WHERE message_id='{message}'");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    /// <summary>Recipient states in envelope order, as "state:code:enhanced".</summary>
    public async Task<string[]> RecipientsAsync(Guid message)
    {
        await using var command = source.CreateCommand(
            $"SELECT concat_ws(':',state,reply_code,enhanced_status) FROM email_outbox_recipients WHERE message_id='{message}' ORDER BY ordinal");
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<string>();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result.ToArray();
    }

    public Task MakeDueAsync() => ExecuteAsync("UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp() WHERE state='pending'");

    public async ValueTask DisposeAsync()
    {
        foreach (var store in stores) await store.DisposeAsync();
        foreach (var role in roles) await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role}");
        dkim.Dispose();
        Credentials.Dispose();
        await database.DisposeAsync();
        await source.DisposeAsync();
    }

    private static CancellationToken Ct => CancellationToken.None;
}
