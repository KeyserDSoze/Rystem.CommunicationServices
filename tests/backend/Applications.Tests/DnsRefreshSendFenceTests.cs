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

namespace Rystem.CommunicationServices.Tests;

/// <summary>002-FR-010: a queued message survives a proof refresh and is denied only by a real state change.</summary>
// The DKIM signing slot is process-wide: classes that sign must not run in parallel.
[Collection("DKIM signing")]
public sealed class DnsRefreshSendFenceTests : PostgresHostFixture
{
    [Fact]
    public async Task Successful_refresh_keeps_a_queued_message_deliverable()
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("before-refresh");

        await lab.RefreshDomainAsync();
        await lab.RefreshDkimAsync();

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
        Assert.Equal(("sent", null), await lab.StateAsync(message));
    }

    [Fact]
    public async Task Message_processed_while_a_refresh_is_in_flight_is_sent()
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("during-refresh");
        await lab.MakeDomainDueAsync();
        Assert.NotNull(await lab.Dns.ClaimAsync(Ct));

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
        Assert.Equal(("sent", null), await lab.StateAsync(message));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resolver_outage_during_refresh_keeps_a_queued_message_deliverable(bool domainAnswered)
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("outage");

        await lab.RefreshDomainAsync(domainAnswered ? Answer.Published : Answer.Unavailable);
        await lab.RefreshDkimAsync(Answer.Unavailable);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
        Assert.Equal(("sent", null), await lab.StateAsync(message));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_reverification_keeps_a_queued_message_deliverable(bool completed)
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("manual");

        // An attempt that ends without a DNS answer only reserves the next concurrency token.
        var (status, attempt) = await lab.Domains.BeginVerificationAsync(lab.Actor, lab.DomainId, Ct);
        Assert.Equal(DomainStatus.Success, status);
        if (completed)
            Assert.Equal(DomainStatus.Success, (await lab.Domains.CompleteVerificationAsync(lab.Actor, attempt!, true, Ct)).Status);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
        Assert.Equal(("sent", null), await lab.StateAsync(message));
    }

    [Fact]
    public async Task Refresh_between_signing_and_handoff_does_not_deny()
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("claimed-around-refresh");
        lab.AfterSigning = () => lab.RefreshDomainAsync();

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
        Assert.Equal(("sent", null), await lab.StateAsync(message));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("disabled and enabled")]
    [InlineData("released")]
    [InlineData("ownership lost")]
    [InlineData("ownership lost and proved again")]
    [InlineData("ownership lost manually and proved again")]
    [InlineData("proof expired")]
    [InlineData("proof expired and proved again")]
    [InlineData("tenant suspended and resumed")]
    public async Task Real_state_change_after_signing_is_denied_at_the_handoff_fence(string change)
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("denied");
        lab.AfterSigning = () => lab.ChangeAsync(change);

        Assert.NotEqual(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
        Assert.Equal(("failed", "authorization_denied"), await lab.StateAsync(message));
        Assert.Equal(0, lab.Sent);
    }

    [Theory]
    [InlineData("disabled and enabled")]
    [InlineData("ownership lost and proved again")]
    [InlineData("proof expired and proved again")]
    [InlineData("tenant suspended and resumed")]
    public async Task Real_state_change_keeps_an_earlier_message_unsent_after_everything_is_proved_again(string change)
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("stale");

        await lab.ChangeAsync(change);
        if (change.StartsWith("tenant", StringComparison.Ordinal)) await lab.RefreshDomainAsync();
        await lab.RefreshDkimAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await lab.DispatchAsync();
            await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp() WHERE state='pending'");
        }
        Assert.Equal("failed", (await lab.StateAsync(message)).Item1);
        Assert.Equal(0, lab.Sent);
    }

    [Theory]
    [InlineData("ownership lost and proved again")]
    [InlineData("tenant suspended and resumed")]
    public async Task Publication_proof_does_not_survive_a_real_state_change(string change)
    {
        await using var lab = await Lab.CreateAsync(this);
        if (change.StartsWith("ownership", StringComparison.Ordinal))
        {
            await lab.RefreshDomainAsync(Answer.Missing);
            await lab.RefreshDomainAsync();
        }
        else
        {
            await lab.ExecuteAsync($"UPDATE tenants SET active=false WHERE id='{lab.TenantId}'; UPDATE tenants SET active=true WHERE id='{lab.TenantId}'");
            await lab.RefreshDomainAsync();
        }
        var message = await lab.EnqueueAsync("after-change");

        Assert.Equal(DispatchCycleResult.RetryRecorded, await lab.DispatchAsync());
        Assert.Equal(("pending", null), await lab.StateAsync(message));

        await lab.RefreshDkimAsync();
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp() WHERE state='pending'");
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.DispatchAsync());
    }

    [Fact]
    public async Task Missing_publication_record_stops_signing_without_denying()
    {
        await using var lab = await Lab.CreateAsync(this);
        var message = await lab.EnqueueAsync("dkim-missing");

        await lab.RefreshDomainAsync();
        await lab.RefreshDkimAsync(Answer.Missing);

        Assert.Equal(DispatchCycleResult.RetryRecorded, await lab.DispatchAsync());
        Assert.Equal(("pending", null), await lab.StateAsync(message));
        Assert.Equal(0, lab.Sent);
    }

    [Fact]
    public async Task Upgrade_from_schema_41_keeps_current_messages_and_denies_stale_ones()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 41);
        var tenant = Guid.NewGuid();
        var current = Guid.NewGuid();
        var stale = Guid.NewGuid();
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        async Task Execute(string sql)
        {
            await using var command = source.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        async Task<bool> Current(Guid domain, long version)
        {
            await using var command = source.CreateCommand(
                $"SELECT authorization_version={version} FROM email_domains WHERE id='{domain}'");
            return (bool)(await command.ExecuteScalarAsync())!;
        }
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Upgrade');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until,verification_version)
                VALUES ('{tenant}','{current}','current.test',repeat('x',84),true,clock_timestamp()+interval '1 hour',7),
                    ('{tenant}','{stale}','stale.test',repeat('x',84),true,clock_timestamp()+interval '1 hour',3);
            """);

        await new PostgresAdministratorStore(source).MigrateAsync();

        // A message queued before the upgrade keeps the version it captured: 7 still matches, 2 never did.
        Assert.True(await Current(current, 7));
        Assert.False(await Current(stale, 2));
        await Execute($"UPDATE email_domains SET verification_version=verification_version+1 WHERE id='{current}'");
        Assert.True(await Current(current, 7));
        // An upgrade repair replays the migration without moving versions that already exist.
        await Execute("DELETE FROM rystem_schema_migrations WHERE version>=42");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.True(await Current(current, 7));
        await Execute($"UPDATE email_domains SET enabled=false,verified_until=NULL WHERE id='{current}'");
        Assert.True(await Current(current, 8));
    }

    private static CancellationToken Ct => CancellationToken.None;

    private enum Answer { Published, Missing, Unavailable }

    private sealed class Lab : IAsyncDisposable, IDomainDns, IDeliveryTransport, IOutboxDkimSigner
    {
        private readonly List<string> roles = [];
        private readonly List<IAsyncDisposable> stores = [];
        private readonly string password = Guid.NewGuid().ToString("N");
        private readonly DomainAdmissionPolicy policy = new(allowTestDomains: true);
        private readonly byte[] wrapping = RandomNumberGenerator.GetBytes(32);
        private DnsRefreshSendFenceTests test = null!;
        private NpgsqlDataSource source = null!;
        private TenantDatabase database = null!;
        private DkimKeyProtector protector = null!;
        private EmailOutboxService outbox = null!;
        private DeliveryService dispatch = null!;
        private CurrentDkimSigner signer = null!;
        private DomainRefreshService domainRefresh = null!;
        private DkimRefreshService dkimRefresh = null!;
        private PostgresApiKeySendAuthorizationStore authorization = null!;
        private readonly Guid adminId = Guid.NewGuid(), senderId = Guid.NewGuid(), keyId = Guid.NewGuid();
        private Guid apiKey;
        private string domainProof = "";
        private string dkimProof = "";
        private Answer answer = Answer.Published;

        public Func<Task>? AfterSigning { get; set; }

        public Guid TenantId { get; } = Guid.NewGuid();
        public Guid DomainId { get; } = Guid.NewGuid();
        public MembershipActor Actor => new(TenantId, adminId, 0);
        public PostgresDnsRefreshStore Dns { get; private set; } = null!;
        public PostgresDomainRegistrationStore Domains { get; private set; } = null!;
        public int Sent { get; private set; }

        public static async Task<Lab> CreateAsync(DnsRefreshSendFenceTests test)
        {
            var lab = new Lab { test = test };
            await lab.InitializeAsync();
            return lab;
        }

        private async Task InitializeAsync()
        {
            source = NpgsqlDataSource.Create(test.ScopedConnection);
            await new PostgresAdministratorStore(source).MigrateAsync();
            database = new TenantDatabase(source, null);
            protector = new DkimKeyProtector("synthetic", wrapping);
            var key = protector.Generate(new DkimKeyIdentity(TenantId, DomainId, keyId, "mail.test"));
            domainProof = "rystem-verification=" + new string('a', 64);
            dkimProof = key.PublicKey.TxtValue;
            await ExecuteAsync($"""
                INSERT INTO tenants(id,name) VALUES ('{TenantId}','Synthetic');
                INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                    VALUES ('{TenantId}','{adminId}','fence','unused',false,0);
                INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                    VALUES ('{TenantId}','{DomainId}','mail.test','{domainProof}',true,clock_timestamp()+interval '1 hour');
                INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{TenantId}','{senderId}','{DomainId}','sender@mail.test');
                INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{TenantId}',1);
                """);
            await using (var insert = source.CreateCommand("""
                INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                    publication_version,publication_verified_until,publication_domain_version)
                VALUES (@tenant,@domain,@key,@public,@wrapping,@envelope,'active',0,clock_timestamp()+interval '1 hour',0)
                """))
            {
                insert.Parameters.AddWithValue("tenant", TenantId);
                insert.Parameters.AddWithValue("domain", DomainId);
                insert.Parameters.AddWithValue("key", keyId);
                insert.Parameters.AddWithValue("public", key.PublicKey.PublicKey);
                insert.Parameters.AddWithValue("wrapping", key.WrappingKeyId);
                insert.Parameters.AddWithValue("envelope", key.Envelope);
                await insert.ExecuteNonQueryAsync();
            }
            apiKey = (await new PostgresApiKeyStore(database, policy)
                .IssueAsync(Actor, "Fence", 30, [new("email.send", GrantTarget.Sender, senderId)], Ct)).Key!.Id;

            var sendRole = await RoleAsync("rystem_api_key_send_snapshot(uuid,uuid,uuid), rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)");
            var enqueueRole = await RoleAsync("rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[])");
            var workerRole = await RoleAsync(Mail.DeliveryLab.WorkerFunctions);
            var signingRole = await RoleAsync("rystem_dkim_signing_snapshot(uuid,uuid), rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint)");
            var dnsRole = await RoleAsync("rystem_dns_claim(), rystem_dns_complete(uuid,uuid,uuid,bigint,integer), rystem_dns_dkim_claim(), rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[])");

            authorization = Track(new PostgresApiKeySendAuthorizationStore(sendRole));
            var enqueue = Track(new PostgresEmailOutboxStore(enqueueRole));
            var worker = Track(new PostgresDeliveryStore(workerRole));
            var signing = Track(new PostgresDkimSigningStore(signingRole));
            Dns = Track(new PostgresDnsRefreshStore(dnsRole));
            await authorization.ValidateAsync(source, database, Ct);
            await enqueue.ValidateAsync(source, database, Ct);
            await worker.ValidateAsync(source, database, Ct);
            await signing.ValidateAsync(source, database, Ct);
            await Dns.ValidateAsync(source, database, Ct);

            outbox = new EmailOutboxService(enqueue, policy);
            dispatch = new DeliveryService(worker, new MimeKitEmailComposer(policy), this, this, policy, TimeProvider.System);
            signer = new CurrentDkimSigner(signing, new DkimMimeSigner(protector), policy);
            domainRefresh = new DomainRefreshService(Dns, this, policy);
            dkimRefresh = new DkimRefreshService(Dns, this, policy);
            Domains = new PostgresDomainRegistrationStore(database);
        }

        private T Track<T>(T store) where T : IAsyncDisposable
        {
            stores.Add(store);
            return store;
        }

        private async Task<string> RoleAsync(string functions)
        {
            var role = "fence_" + Guid.NewGuid().ToString("N");
            roles.Add(role);
            await ExecuteAsync($"""
                CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {test.schema} TO {role};
                GRANT EXECUTE ON FUNCTION {functions} TO {role};
                """);
            return new NpgsqlConnectionStringBuilder(test.ScopedConnection) { Username = role, Password = password }.ConnectionString;
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var command = source.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<Guid> EnqueueAsync(string idempotency)
        {
            var fence = (await new ApiKeySendAuthorizationService(authorization, policy).AuthorizeAsync(
                new AuthenticatedApiKey(TenantId, apiKey, DateTimeOffset.UtcNow.AddDays(1)), senderId, "sender@mail.test", Ct))!;
            var result = await outbox.EnqueueAsync(fence, EmailSubmission.TryCreate(senderId, fence.Address,
                ["first@example.org"], "Subject", "Body", idempotency)!, Ct);
            Assert.Equal(OutboxEnqueueStatus.Enqueued, result.Status);
            return result.MessageId!.Value;
        }

        public Task<DispatchCycleResult> DispatchAsync() => dispatch.RunOnceAsync(Ct);

        public async Task<(string, string?)> StateAsync(Guid message)
        {
            await using var command = source.CreateCommand($"SELECT state,failure_code FROM email_outbox WHERE id='{message}'");
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }

        public Task MakeDomainDueAsync() =>
            ExecuteAsync($"UPDATE email_domains SET next_check_at=clock_timestamp()-interval '1 minute' WHERE id='{DomainId}'");

        public async Task RefreshDomainAsync(Answer result = Answer.Published)
        {
            await MakeDomainDueAsync();
            answer = result;
            Assert.True(await domainRefresh.RunOnceAsync(Ct));
        }

        public async Task RefreshDkimAsync(Answer result = Answer.Published)
        {
            await ExecuteAsync($"UPDATE email_dkim_keys SET refresh_next_at=clock_timestamp()-interval '1 minute' WHERE id='{keyId}'");
            answer = result;
            Assert.True(await dkimRefresh.RunOnceAsync(Ct));
        }

        public async Task ProveAsync(bool matched = true)
        {
            var (status, attempt) = await Domains.BeginVerificationAsync(Actor, DomainId, Ct);
            Assert.Equal(DomainStatus.Success, status);
            Assert.Equal(matched ? DomainStatus.Success : DomainStatus.ProofMissing,
                (await Domains.CompleteVerificationAsync(Actor, attempt!, matched, Ct)).Status);
        }

        public async Task SetEnabledAsync(bool enabled) =>
            Assert.Equal(DomainStatus.Success, await Domains.SetEnabledAsync(Actor, DomainId, enabled, Ct));

        public Task ExpireProofAsync() =>
            ExecuteAsync($"UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 second' WHERE id='{DomainId}'");

        public async Task ChangeAsync(string change)
        {
            switch (change)
            {
                case "disabled":
                    await SetEnabledAsync(false);
                    break;
                case "disabled and enabled":
                    await SetEnabledAsync(false);
                    await SetEnabledAsync(true);
                    await ProveAsync();
                    break;
                case "released":
                    Assert.Equal(DomainStatus.Success, await Domains.ReleaseAsync(Actor, DomainId, Ct));
                    break;
                case "ownership lost":
                    await RefreshDomainAsync(Answer.Missing);
                    break;
                case "ownership lost and proved again":
                    await RefreshDomainAsync(Answer.Missing);
                    await RefreshDomainAsync();
                    break;
                case "ownership lost manually and proved again":
                    await ProveAsync(matched: false);
                    await ProveAsync();
                    break;
                case "proof expired":
                    await ExpireProofAsync();
                    break;
                case "proof expired and proved again":
                    await ExpireProofAsync();
                    await RefreshDomainAsync();
                    break;
                case "tenant suspended and resumed":
                    await ExecuteAsync($"UPDATE tenants SET active=false WHERE id='{TenantId}'; UPDATE tenants SET active=true WHERE id='{TenantId}'");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change), change, null);
            }
        }

        public async Task<SignedOutboundEmail?> SignAsync(OutboxLease lease, OutboundEmail unsignedEmail, CancellationToken ct)
        {
            var signed = await signer.SignAsync(lease, unsignedEmail, ct);
            if (AfterSigning is { } change)
            {
                Assert.NotNull(signed);
                AfterSigning = null;
                await change();
            }
            return signed;
        }

        public Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(answer switch
            {
                Answer.Unavailable => null,
                Answer.Missing => [],
                _ => [name.StartsWith("_rystem-verification.", StringComparison.Ordinal) ? domainProof : dkimProof]
            });

        public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
        {
            if (await beginHandoff(ct) is not { } grant) return new(false, [], "not_started");
            Sent++;
            return new(true, grant.Recipients.Select(x => new RecipientOutcome(x, RecipientState.Accepted, 250)).ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var store in stores) await store.DisposeAsync();
            foreach (var role in roles) await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role}");
            protector.Dispose();
            await database.DisposeAsync();
            await source.DisposeAsync();
        }
    }
}
