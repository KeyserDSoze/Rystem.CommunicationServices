using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SenderPersistenceTests : IAsyncLifetime
{
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string role = "sender_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private readonly Guid tenant = Guid.NewGuid(), foreignTenant = Guid.NewGuid(), admin = Guid.NewGuid(), otherAdmin = Guid.NewGuid();
    private readonly Guid domain = Guid.NewGuid(), foreignDomain = Guid.NewGuid();
    private readonly Guid signingKey=Guid.NewGuid();
    private DkimHandoffRevision SigningRevision => new(tenant,domain,signingKey,0,0);
    private NpgsqlDataSource source = null!;
    private TenantDatabase database = null!;
    private PostgresSenderStore store = null!;
    private MembershipActor Actor => new(tenant, admin, 0);
    private CancellationToken Ct => CancellationToken.None;
    private static readonly TransportKind[] Kinds = [TransportKind.PlatformRelay, TransportKind.TenantRelay];

    // As the schema owner, for tests that drive the delivery functions directly.
    private async Task<(Guid Delivery, Guid Lease)> ClaimRawAsync()
    {
        await using var claim = source.CreateCommand("SELECT delivery_id,lease_id FROM rystem_delivery_claim(ARRAY[1,2])");
        await using var reader = await claim.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetGuid(0), reader.GetGuid(1));
    }

    public async Task InitializeAsync()
    {
        await using var root = new NpgsqlConnection(connection);
        await root.OpenAsync();
        await using (var setup = new NpgsqlCommand($"CREATE SCHEMA {schema}; CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;", root))
            await setup.ExecuteNonQueryAsync();
        var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
        source = NpgsqlDataSource.Create(scoped.ConnectionString);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Tenant'),('{foreignTenant}','Other');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','admin','unused',false,0),('{foreignTenant}','{otherAdmin}','other','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour'),
                    ('{foreignTenant}','{foreignDomain}','other.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                publication_version,publication_verified_until,publication_domain_version)
                VALUES ('{tenant}','{domain}','{signingKey}','synthetic','test',decode(repeat('00',30),'hex'),
                    'active',0,clock_timestamp()+interval '1 hour',0);
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT SELECT, UPDATE(name) ON tenants TO {role};
            GRANT SELECT, UPDATE(version) ON administrators TO {role};
            GRANT SELECT, UPDATE(verification_version) ON email_domains TO {role};
            GRANT SELECT, INSERT(tenant_id,id,domain_id,address,display_name), UPDATE(enabled,version,display_name,profile_version) ON email_senders TO {role};
            GRANT SELECT, INSERT ON email_sender_audit TO {role};
            GRANT SELECT, INSERT(tenant_id,id,name,service_id), UPDATE(enabled,version) ON email_sender_groups TO {role};
            GRANT SELECT, INSERT(tenant_id,id,name), UPDATE(name,archived_at,version) ON organization_services TO {role};
            GRANT SELECT, INSERT, DELETE ON email_sender_group_members TO {role};
            GRANT SELECT, INSERT ON email_sender_group_audit TO {role};
            GRANT SELECT(tenant_id,id,name,created_at,expires_at,revoked_at,replaced_by,service_id) ON email_api_keys TO {role};
            GRANT SELECT ON email_api_key_grants,email_api_key_audit TO {role};
            GRANT EXECUTE ON FUNCTION rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[]) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_api_key_revoke(uuid,uuid,bigint,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_api_key_rotate(uuid,uuid,bigint,uuid,uuid,bytea,integer) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_dns_reserve_manual() TO {role};
            GRANT EXECUTE ON FUNCTION rystem_mail_admin_mailbox(uuid,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_mail_notice_prepare(uuid,uuid,uuid), rystem_mail_notice_deliver(uuid,uuid,uuid,bigint,text,bytea,jsonb) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_transport_return_path(uuid,uuid,bigint) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_unsubscribe_list(uuid,uuid,bigint,text,text,integer), rystem_unsubscribe_remove(uuid,uuid,bigint,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_webhook_list(uuid,uuid,bigint), rystem_webhook_create(uuid,uuid,bigint,uuid,text,text[],boolean,uuid,text,bytea), rystem_webhook_update(uuid,uuid,bigint,uuid,text,text[],boolean,bigint), rystem_webhook_set_enabled(uuid,uuid,bigint,uuid,boolean,bigint), rystem_webhook_delete(uuid,uuid,bigint,uuid,bigint), rystem_webhook_test(uuid,uuid,bigint,uuid,uuid), rystem_webhook_rotate(uuid,uuid,bigint,uuid,uuid,text,bytea,integer,bigint), rystem_webhook_deliveries(uuid,uuid,bigint,uuid,text,uuid,integer), rystem_webhook_redeliver(uuid,uuid,bigint,uuid,uuid), rystem_webhook_replay(uuid,uuid,bigint,uuid,timestamptz,timestamptz,text[],uuid), rystem_admin_attachment_policy(uuid,uuid,bigint), rystem_admin_attachment_policy_save(uuid,uuid,bigint,bigint,text,integer,bigint,bigint) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_readiness(uuid,uuid,bigint) TO {role};
            GRANT EXECUTE ON FUNCTION rystem_transport_read(uuid,uuid,bigint), rystem_transport_save(uuid,uuid,bigint,smallint,text,integer,smallint,text,bytea,text,smallint,integer,bigint), rystem_transport_secret(uuid,uuid,bigint), rystem_transport_selection(uuid), rystem_transport_test_reserve(uuid,uuid,bigint), rystem_transport_direct_dns(uuid,uuid,bigint), rystem_transport_readiness(uuid,uuid,bigint), rystem_transport_readiness_save(uuid,uuid,bigint,uuid,text[]), rystem_admin_message_list(uuid,uuid,bigint,uuid,text,uuid,timestamptz,timestamptz,uuid,integer,uuid), rystem_admin_test_sender(uuid,uuid,bigint,uuid), rystem_admin_message_events(uuid,uuid,bigint,uuid), rystem_admin_outbox_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text), rystem_admin_outbox_test_replay(uuid,uuid,bigint,text,bytea), rystem_admin_content_refused(uuid,uuid,bigint), rystem_admin_content_precheck(uuid,uuid,bigint,uuid,integer), rystem_admin_outbox_template_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text,text,uuid,integer,bigint,bytea), rystem_admin_sending_view(uuid,uuid,bigint) TO {role};
            """);
        scoped.Username = role;
        scoped.Password = password;
        database = new(source, scoped.ConnectionString);
        await database.ValidateAsync();
        store = new(database, new DomainAdmissionPolicy(allowTestDomains: true));
    }

    public async Task DisposeAsync()
    {
        if (database is not null) await database.DisposeAsync();
        if (source is not null) await source.DisposeAsync();
        await using var root = new NpgsqlConnection(connection);
        await root.OpenAsync();
        await using var cleanup = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP ROLE IF EXISTS {role};", root);
        await cleanup.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Concurrent_duplicate_is_rejected_and_mutations_are_audited()
    {
        var results = await Task.WhenAll(store.CreateAsync(Actor, domain, "Sales@MAIL.TEST", Ct),
            store.CreateAsync(Actor, domain, "Sales@mail.test", Ct));
        var created = Assert.Single(results, x => x.Status == DomainStatus.Success).Sender!;
        Assert.Single(results, x => x.Status == DomainStatus.Conflict);
        Assert.Equal("Sales@mail.test", created.Identity.Address);
        Assert.Equal(0L, created.Version);
        Assert.Equal(DomainStatus.Success, (await store.CreateAsync(Actor, domain, "sales@mail.test", Ct)).Status);
        var disabled = (await store.SetEnabledAsync(Actor, created.Identity.Id, false, Ct)).Sender!;
        Assert.False(disabled.Identity.Enabled);
        Assert.Equal(1L, disabled.Version);
        Assert.Equal(1L, (await store.SetEnabledAsync(Actor, created.Identity.Id, false, Ct)).Sender!.Version);
        Assert.Equal(2L, (await store.SetEnabledAsync(Actor, created.Identity.Id, true, Ct)).Sender!.Version);
        Assert.Equal(2, (await store.ListAsync(Actor, null, 100, Ct)).Senders!.Count);
        await using var count = source.CreateCommand("SELECT count(*) FROM email_sender_audit");
        Assert.Equal(4L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Display_name_is_validated_normalized_profile_versioned_audited_and_tenant_scoped()
    {
        Assert.Equal(DomainStatus.Invalid, (await store.CreateAsync(Actor, domain, "a@mail.test", "billing@other.test", Ct)).Status);
        Assert.Empty((await store.ListAsync(Actor, null, 100, Ct)).Senders!);
        var created = (await store.CreateAsync(Actor, domain, "a@mail.test", "  Acme Billing ", Ct)).Sender!;
        Assert.Equal("Acme Billing", created.DisplayName);
        Assert.Equal((0L, 0L), (created.Version, created.ProfileVersion));
        var plain = (await store.CreateAsync(Actor, domain, "b@mail.test", Ct)).Sender!;
        Assert.Null(plain.DisplayName);
        var id = created.Identity.Id;

        var renamed = await store.SetDisplayNameAsync(Actor, id, 0, "Caffe\u0300", Ct);
        Assert.Equal(DomainStatus.Success, renamed.Status);
        Assert.Equal("Caff\u00e8", renamed.Sender!.DisplayName);
        Assert.Equal((0L, 1L), (renamed.Sender.Version, renamed.Sender.ProfileVersion));
        Assert.Equal(DomainStatus.Conflict, (await store.SetDisplayNameAsync(Actor, id, 0, "Stale", Ct)).Status);
        Assert.Equal(DomainStatus.Invalid, (await store.SetDisplayNameAsync(Actor, id, 1, "Acme <hidden>", Ct)).Status);
        Assert.Equal(DomainStatus.Invalid, (await store.SetDisplayNameAsync(Actor, id, 1, " ", Ct)).Status);
        Assert.Equal(1L, (await store.SetDisplayNameAsync(Actor, id, 1, "Caff\u00e8", Ct)).Sender!.ProfileVersion);
        Assert.Equal(DomainStatus.NotFound, (await store.SetDisplayNameAsync(new(foreignTenant, otherAdmin, 0), id, 1, "Foreign", Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden, (await store.SetDisplayNameAsync(Actor with { Version = 1 }, id, 1, "Stale actor", Ct)).Status);

        // A disabled sender keeps its name and can still be renamed; enabling does not touch the profile.
        var disabled = (await store.SetEnabledAsync(Actor, id, false, Ct)).Sender!;
        Assert.Equal(("Caff\u00e8", 1L, 1L), (disabled.DisplayName, disabled.ProfileVersion, disabled.Version));
        var cleared = (await store.SetDisplayNameAsync(Actor, id, 1, null, Ct)).Sender!;
        Assert.Null(cleared.DisplayName);
        Assert.Equal((2L, 1L), (cleared.ProfileVersion, cleared.Version));
        var listed = Assert.Single((await store.ListAsync(Actor, null, 100, Ct)).Senders!, x => x.Identity.Id == id);
        Assert.Equal(cleared with { Identity = cleared.Identity }, listed);
        await using var count = source.CreateCommand(
            $"SELECT count(*) FROM email_sender_audit WHERE sender_id='{id}' AND action='sender.display_name_changed'");
        Assert.Equal(2L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Concurrent_renames_against_one_profile_version_have_one_winner()
    {
        var id = (await store.CreateAsync(Actor, domain, "a@mail.test", Ct)).Sender!.Identity.Id;
        var results = await Task.WhenAll(store.SetDisplayNameAsync(Actor, id, 0, "First", Ct),
            store.SetDisplayNameAsync(Actor, id, 0, "Second", Ct));
        var winner = Assert.Single(results, x => x.Status == DomainStatus.Success).Sender!;
        Assert.Single(results, x => x.Status == DomainStatus.Conflict);
        Assert.Equal(winner.DisplayName, Assert.Single((await store.ListAsync(Actor, null, 100, Ct)).Senders!).DisplayName);
    }

    [Fact]
    public async Task Display_name_columns_require_exact_tenant_grants()
    {
        await using (var columns = source.CreateCommand($"""
            SELECT count(*) FROM information_schema.columns WHERE table_schema='{schema}'
                AND table_name='email_senders' AND column_name IN ('display_name','profile_version')
            """))
            Assert.Equal(2L, (long)(await columns.ExecuteScalarAsync())!);
        await database.ValidateAsync();
        foreach (var privilege in new[] { "INSERT(display_name)", "UPDATE(display_name)", "UPDATE(profile_version)" })
        {
            await Execute($"REVOKE {privilege} ON email_senders FROM {role}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => database.ValidateAsync());
            await Execute($"GRANT {privilege} ON email_senders TO {role}");
        }
        foreach (var privilege in new[] { "INSERT(profile_version)", "UPDATE(address)" })
        {
            await Execute($"GRANT {privilege} ON email_senders TO {role}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => database.ValidateAsync());
            await Execute($"REVOKE {privilege} ON email_senders FROM {role}");
        }
        await database.ValidateAsync();
    }

    [Fact]
    public async Task Queued_message_keeps_the_accepted_name_after_rename_and_purge_clears_it()
    {
        var policy = new DomainAdmissionPolicy(allowTestDomains: true);
        var keys = new PostgresApiKeyStore(database, policy);
        var sender = (await store.CreateAsync(Actor, domain, "a@mail.test", "Accepted Name", Ct)).Sender!.Identity.Id;
        var key = (await keys.IssueAsync(Actor, "Names", 30, [new("email.send", GrantTarget.Sender, sender)], Ct)).Key!;
        var fence = new ApiKeySendFence(tenant, key.Id, sender, domain, "a@mail.test", "mail.test", 0, 0, 0, null, null);
        var outboxRole = "outbox_" + Guid.NewGuid().ToString("N");
        var workerRole = "worker_" + Guid.NewGuid().ToString("N");
        var retentionRole = "retention_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {outboxRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            CREATE ROLE {workerRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            CREATE ROLE {retentionRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {outboxRole},{workerRole},{retentionRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {outboxRole};
            GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {workerRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_retention() TO {retentionRole};
            """);
        try
        {
            string ConnectionFor(string name) => new NpgsqlConnectionStringBuilder(connection)
                { SearchPath = schema, Username = name, Password = password }.ConnectionString;
            await using var outbox = new PostgresEmailOutboxStore(ConnectionFor(outboxRole));
            await using var worker = new PostgresDeliveryStore(ConnectionFor(workerRole));
            await using var retention = new PostgresOutboxRetentionStore(ConnectionFor(retentionRole));
            await outbox.ValidateAsync(source, database, Ct);
            await worker.ValidateAsync(source, database, Ct);
            await retention.ValidateAsync(source, database, Ct);
            var service = new EmailOutboxService(outbox, policy);
            async Task<(OutboxEnqueueStatus Status, Guid? Id)> Enqueue(string idempotency)
            {
                var result = await service.EnqueueAsync(fence, EmailSubmission.TryCreate(sender, fence.Address,
                    ["b@example.net"], "Subject", "Body", idempotency)!, Ct);
                return (result.Status, result.MessageId);
            }
            async Task<object?> Stored(Guid? id)
            {
                await using var command = source.CreateCommand($"SELECT from_display_name FROM email_outbox WHERE id='{id}'");
                return await command.ExecuteScalarAsync(Ct);
            }
            var first = await Enqueue("first");
            Assert.Equal(OutboxEnqueueStatus.Enqueued, first.Status);
            Assert.Equal(DomainStatus.Success, (await store.SetDisplayNameAsync(Actor, sender, 0, "Renamed", Ct)).Status);
            // The name is in no fingerprint: a retry after the rename is still the same message.
            Assert.Equal((OutboxEnqueueStatus.Duplicate, first.Id), await Enqueue("first"));
            var second = await Enqueue("second");
            Assert.Equal(DomainStatus.Success, (await store.SetDisplayNameAsync(Actor, sender, 1, null, Ct)).Status);
            var third = await Enqueue("third");
            Assert.Equal("Accepted Name", await Stored(first.Id));
            Assert.Equal("Renamed", await Stored(second.Id));
            Assert.Equal(DBNull.Value, await Stored(third.Id));

            var leases = new Dictionary<Guid, DeliveryLease>();
            while (await worker.ClaimAsync(Kinds, Ct) is { } lease) leases.Add(lease.Reference.MessageId, lease);
            Assert.Equal("Accepted Name", leases[first.Id!.Value].Message.FromDisplayName);
            Assert.Equal("Renamed", leases[second.Id!.Value].Message.FromDisplayName);
            Assert.Null(leases[third.Id!.Value].Message.FromDisplayName);
            Assert.DoesNotContain("Accepted Name", JsonSerializer.Serialize(leases[first.Id.Value]), StringComparison.Ordinal);
            var envelope = OutboundEnvelope.TryCreate(leases[first.Id.Value].Message, policy)!;
            Assert.Equal("Accepted Name", envelope.FromDisplayName);
            // Renaming is not an authorization change, so the queued message may still start handoff.
            var accepted = leases[first.Id.Value].Reference;
            var route = (await worker.RouteAsync(accepted, Ct))!;
            Assert.NotNull(await worker.BeginAsync(accepted, SigningRevision, route.Revision, Ct));
            Assert.True(await worker.CompleteAsync(accepted, [new(1, RecipientState.Accepted)], null, TimeSpan.Zero, Ct));

            // A stored name the domain rule would not produce is never handed to transport; the message is not failed for it.
            await Execute($"UPDATE email_outbox SET from_display_name='  padded ' WHERE id='{second.Id}'");
            await Execute($"UPDATE email_outbox_deliveries SET state='pending',lease_id=NULL,lease_until=NULL,next_attempt_at=clock_timestamp()-interval '1 second' WHERE message_id='{second.Id}'");
            await Assert.ThrowsAsync<InvalidDataException>(() => worker.ClaimAsync(Kinds, Ct));
            await using (var state = source.CreateCommand($"SELECT state FROM email_outbox WHERE id='{second.Id}'"))
                Assert.Equal("leased", await state.ExecuteScalarAsync(Ct));


            await Execute($"UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days' WHERE id='{first.Id}'");
            Assert.Equal(1, (await retention.RunBatchAsync(Ct)).Purged);
            Assert.Equal(DBNull.Value, await Stored(first.Id));
            Assert.Equal((OutboxEnqueueStatus.Duplicate, first.Id), await Enqueue("first"));
        }
        finally
        {
            foreach (var name in new[] { outboxRole, workerRole, retentionRole })
                await Execute($"DROP OWNED BY {name}; DROP ROLE {name}");
        }
    }

    [Fact]
    public async Task Denies_foreign_ids_stale_actors_expired_and_retired_domains()
    {
        Assert.Equal(DomainStatus.NotFound, (await store.CreateAsync(Actor, foreignDomain, "a@other.test", Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await store.CreateAsync(Actor, domain, "a@child.mail.test", Ct)).Status);
        var other = new MembershipActor(foreignTenant, otherAdmin, 0);
        var foreign = (await store.CreateAsync(other, foreignDomain, "a@other.test", Ct)).Sender!;
        Assert.Equal(DomainStatus.NotFound, (await store.SetEnabledAsync(Actor, foreign.Identity.Id, false, Ct)).Status);
        Assert.Empty((await store.ListAsync(Actor, null, 100, Ct)).Senders!);
        Assert.Equal(DomainStatus.Forbidden, (await store.CreateAsync(Actor with { Version = 1 }, domain, "a@mail.test", Ct)).Status);
        var sender = (await store.CreateAsync(Actor, domain, "a@mail.test", Ct)).Sender!;
        await Execute($"UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 second' WHERE id='{domain}'");
        Assert.Equal(DomainStatus.Conflict, (await store.CreateAsync(Actor, domain, "b@mail.test", Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await store.SetEnabledAsync(Actor, sender.Identity.Id, false, Ct)).Status);
        Assert.Equal(DomainStatus.Conflict, (await store.SetEnabledAsync(Actor, sender.Identity.Id, true, Ct)).Status);
        await Execute($"UPDATE email_domains SET retired=true,claimed=false,enabled=false,verified_until=NULL WHERE id='{domain}'");
        var replacement = Guid.NewGuid();
        await Execute($"INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until) VALUES ('{tenant}','{replacement}','mail.test',repeat('y',84),true,clock_timestamp()+interval '1 hour')");
        Assert.Equal(DomainStatus.Conflict, (await store.SetEnabledAsync(Actor, sender.Identity.Id, true, Ct)).Status);
        Assert.Equal(DomainStatus.Success, (await store.CreateAsync(Actor, replacement, "a@mail.test", Ct)).Status);

        await using var scope = await database.OpenAsync(tenant, Ct);
        await using var visible = new NpgsqlCommand("SELECT count(*) FROM email_senders WHERE tenant_id=@foreign", scope.Connection, scope.Transaction);
        visible.Parameters.AddWithValue("foreign", foreignTenant);
        Assert.Equal(0L, (long)(await visible.ExecuteScalarAsync())!);
        await using var write = new NpgsqlCommand("UPDATE email_senders SET enabled=false WHERE tenant_id=@foreign", scope.Connection, scope.Transaction);
        write.Parameters.AddWithValue("foreign", foreignTenant);
        Assert.Equal(0, await write.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Groups_span_own_domains_and_version_fence_concurrent_changes()
    {
        var groups = new PostgresSenderGroupStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        var second = Guid.NewGuid();
        await Execute($"INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until) VALUES ('{tenant}','{second}','second.test',repeat('z',84),true,clock_timestamp()+interval '1 hour')");
        var firstSender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var secondSender = (await store.CreateAsync(Actor,second,"b@second.test",Ct)).Sender!.Identity.Id;
        var foreign = (await store.CreateAsync(new(foreignTenant,otherAdmin,0),foreignDomain,"c@other.test",Ct)).Sender!.Identity.Id;
        var group = (await groups.CreateAsync(Actor,"Operations",Ct)).Group!;
        Assert.Equal(DomainStatus.Conflict,(await groups.CreateAsync(Actor,"Operations",Ct)).Status);
        Assert.Equal(DomainStatus.NotFound,(await groups.SetMemberAsync(Actor,group.Id,0,foreign,true,Ct)).Status);
        var results = await Task.WhenAll(groups.SetMemberAsync(Actor,group.Id,0,firstSender,true,Ct),
            groups.SetMemberAsync(Actor,group.Id,0,secondSender,true,Ct));
        var one = Assert.Single(results,x=>x.Status==DomainStatus.Success).Group!;
        Assert.Single(results,x=>x.Status==DomainStatus.Conflict);
        var missing = one.SenderIds.Contains(firstSender) ? secondSender : firstSender;
        var both = (await groups.SetMemberAsync(Actor,group.Id,1,missing,true,Ct)).Group!;
        Assert.Equal(2L,both.Version);
        Assert.Equal(2,both.SenderIds.Count);
        Assert.Contains(firstSender,both.SenderIds);
        Assert.Contains(secondSender,both.SenderIds);
        Assert.Equal(DomainStatus.Conflict,(await groups.SetMemberAsync(Actor,group.Id,2,firstSender,true,Ct)).Status);
        Assert.Equal(DomainStatus.Success,(await groups.SetEnabledAsync(Actor,group.Id,2,false,Ct)).Status);
        Assert.Equal(DomainStatus.Success,(await groups.SetMemberAsync(Actor,group.Id,3,firstSender,false,Ct)).Status);
        Assert.Equal(DomainStatus.Conflict,(await groups.SetMemberAsync(Actor,group.Id,4,firstSender,true,Ct)).Status);
        Assert.Equal(DomainStatus.Success,(await groups.SetEnabledAsync(Actor,group.Id,4,true,Ct)).Status);
        await store.SetEnabledAsync(Actor,firstSender,false,Ct);
        Assert.Equal(DomainStatus.Conflict,(await groups.SetMemberAsync(Actor,group.Id,5,firstSender,true,Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden,(await groups.SetEnabledAsync(Actor with {Version=1},group.Id,5,false,Ct)).Status);
        var listed = Assert.Single((await groups.ListAsync(Actor,null,100,Ct)).Groups!);
        Assert.Equal(5L,listed.Version);
        Assert.Single(listed.SenderIds);
        Assert.Empty((await groups.ListAsync(new(foreignTenant,otherAdmin,0),null,100,Ct)).Groups!);
        await using var count = source.CreateCommand("SELECT count(*) FROM email_sender_group_audit");
        Assert.Equal(6L,(long)(await count.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" bad")]
    [InlineData("bad ")]
    [InlineData("bad\\nname")]
    public async Task Rejects_invalid_group_names(string? name)
    {
        var groups = new PostgresSenderGroupStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        Assert.Equal(DomainStatus.Invalid,(await groups.CreateAsync(Actor,name,Ct)).Status);
    }

    [Fact]
    public async Task Api_key_issuance_persists_digest_and_immutable_grants_without_disclosing_secret()
    {
        var policy = new DomainAdmissionPolicy(allowTestDomains:true);
        var keys = new PostgresApiKeyStore(database,policy);
        var groups = new PostgresSenderGroupStore(database,policy);
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var group = (await groups.CreateAsync(Actor,"Operations",Ct)).Group!.Id;
        var grants = new SendGrant[] { new("email.send",GrantTarget.Sender,sender),new("email.send",GrantTarget.Group,group) };
        var result = await keys.IssueAsync(Actor,"Integration",30,grants,Ct);
        Assert.Equal(DomainStatus.Success,result.Status);
        var token = result.Credential!.RevealOnce()!;
        Assert.Null(result.Credential.RevealOnce());
        Assert.DoesNotContain(token,JsonSerializer.Serialize(result),StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromDays(30),result.Key!.ExpiresAt-result.Key.CreatedAt);
        var listed = Assert.Single((await keys.ListAsync(Actor,null,100,Ct)).Keys!);
        Assert.Equal(result.Key.Id,listed.Id);
        Assert.Equal(grants.Length,listed.Grants.Count);
        Assert.Contains(grants[0],listed.Grants);
        Assert.Contains(grants[1],listed.Grants);
        Assert.DoesNotContain(token,JsonSerializer.Serialize(listed),StringComparison.Ordinal);
        await using (var digest = source.CreateCommand("SELECT digest FROM email_api_keys WHERE id=@id"))
        {
            digest.Parameters.AddWithValue("id",listed.Id);
            Assert.True(ApiKeyCredential.Verify(token,listed.Id,(byte[])(await digest.ExecuteScalarAsync(Ct))!));
        }
        await using (var count = source.CreateCommand("SELECT count(*) FROM email_api_key_audit"))
            Assert.Equal(1L,(long)(await count.ExecuteScalarAsync(Ct))!);

        await using (var scope = await database.OpenAsync(tenant,Ct))
        {
            await using var denied = new NpgsqlCommand("SELECT digest FROM email_api_keys",scope.Connection,scope.Transaction);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
        }
        await using (var scope = await database.OpenAsync(tenant,Ct))
        {
            await using var denied = new NpgsqlCommand("DELETE FROM email_api_key_grants",scope.Connection,scope.Transaction);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteNonQueryAsync(Ct))).SqlState);
        }
        await using (var scope = await database.OpenAsync(tenant,Ct))
        {
            await using var denied = new NpgsqlCommand("INSERT INTO email_api_key_grants(tenant_id,key_id,target_kind,target_id) VALUES (@tenant,@key,1,@sender)",scope.Connection,scope.Transaction);
            denied.Parameters.AddWithValue("tenant",tenant);
            denied.Parameters.AddWithValue("key",listed.Id);
            denied.Parameters.AddWithValue("sender",sender);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteNonQueryAsync(Ct))).SqlState);
        }
        Assert.Empty((await keys.ListAsync(new(foreignTenant,otherAdmin,0),null,100,Ct)).Keys!);
    }

    [Fact]
    public async Task Api_key_issuance_denies_stale_actor_foreign_or_ineligible_targets_and_invalid_lifetime()
    {
        var policy = new DomainAdmissionPolicy(allowTestDomains:true);
        var keys = new PostgresApiKeyStore(database,policy);
        var groups = new PostgresSenderGroupStore(database,policy);
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var other = new MembershipActor(foreignTenant,otherAdmin,0);
        var foreign = (await store.CreateAsync(other,foreignDomain,"b@other.test",Ct)).Sender!.Identity.Id;
        var group = (await groups.CreateAsync(Actor,"Operations",Ct)).Group!.Id;
        var direct = new SendGrant("email.send",GrantTarget.Sender,sender);
        var viaGroup = new SendGrant("email.send",GrantTarget.Group,group);
        Assert.Equal(DomainStatus.Invalid,(await keys.IssueAsync(Actor,"Integration",0,[direct],Ct)).Status);
        Assert.Equal(DomainStatus.Invalid,(await keys.IssueAsync(Actor,"Integration",366,[direct],Ct)).Status);
        Assert.Equal(DomainStatus.Invalid,(await keys.IssueAsync(Actor,"Integration",1,[direct,direct],Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden,(await keys.IssueAsync(Actor with {Version=1},"Integration",1,[direct],Ct)).Status);
        Assert.Equal(DomainStatus.NotFound,(await keys.IssueAsync(Actor,"Integration",1,[direct with {TargetId=foreign}],Ct)).Status);
        await groups.SetEnabledAsync(Actor,group,0,false,Ct);
        Assert.Equal(DomainStatus.Conflict,(await keys.IssueAsync(Actor,"Integration",1,[direct,viaGroup],Ct)).Status);
        await Execute($"UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 second' WHERE id='{domain}'");
        Assert.Equal(DomainStatus.Conflict,(await keys.IssueAsync(Actor,"Integration",1,[direct],Ct)).Status);
        Assert.Empty((await keys.ListAsync(Actor,null,100,Ct)).Keys!);
        await using var count = source.CreateCommand("SELECT count(*) FROM email_api_key_audit");
        Assert.Equal(0L,(long)(await count.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task Api_key_rotation_has_one_winner_preserves_grants_and_revokes_old_key()
    {
        var keys = new PostgresApiKeyStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var grant = new SendGrant("email.send",GrantTarget.Sender,sender);
        var original = await keys.IssueAsync(Actor,"Integration",30,[grant],Ct);
        Assert.Equal(DomainStatus.Success,original.Status);
        var oldId = original.Key!.Id;
        var oldToken = original.Credential!.RevealOnce()!;
        var rotations = await Task.WhenAll(keys.RotateAsync(Actor,oldId,60,Ct),keys.RotateAsync(Actor,oldId,60,Ct));
        var winner = Assert.Single(rotations,x=>x.Status==DomainStatus.Success);
        Assert.Single(rotations,x=>x.Status==DomainStatus.Conflict);
        var newId = winner.Key!.Id;
        Assert.NotEqual(oldId,newId);
        Assert.NotEqual(oldToken,winner.Credential!.RevealOnce());
        Assert.Equal(grant,Assert.Single(winner.Key.Grants));
        Assert.Equal(TimeSpan.FromDays(60),winner.Key.ExpiresAt-winner.Key.CreatedAt);
        var listed = (await keys.ListAsync(Actor,null,100,Ct)).Keys!;
        var old = Assert.Single(listed,x=>x.Id==oldId);
        Assert.NotNull(old.RevokedAt);
        Assert.Equal(newId,old.ReplacedBy);
        Assert.Null(Assert.Single(listed,x=>x.Id==newId).RevokedAt);
        Assert.Equal(DomainStatus.Success,await keys.RevokeAsync(Actor,oldId,Ct));
        Assert.Equal(DomainStatus.Conflict,(await keys.RotateAsync(Actor,oldId,30,Ct)).Status);
        Assert.Equal(DomainStatus.Success,await keys.RevokeAsync(Actor,newId,Ct));
        Assert.Equal(DomainStatus.Success,await keys.RevokeAsync(Actor,newId,Ct));
        Assert.Equal(DomainStatus.Conflict,(await keys.RotateAsync(Actor,newId,30,Ct)).Status);
        Assert.Equal(DomainStatus.NotFound,await keys.RevokeAsync(new(foreignTenant,otherAdmin,0),oldId,Ct));
        Assert.Equal(DomainStatus.NotFound,(await keys.RotateAsync(new(foreignTenant,otherAdmin,0),oldId,30,Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden,await keys.RevokeAsync(Actor with {Version=1},oldId,Ct));
        await using var count = source.CreateCommand("SELECT count(*) FROM email_api_key_audit");
        Assert.Equal(4L,(long)(await count.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task Failed_rotation_does_not_revoke_original_and_expired_key_cannot_rotate()
    {
        var keys = new PostgresApiKeyStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var grant = new SendGrant("email.send",GrantTarget.Sender,sender);
        var original = (await keys.IssueAsync(Actor,"Integration",30,[grant],Ct)).Key!;
        await store.SetEnabledAsync(Actor,sender,false,Ct);
        Assert.Equal(DomainStatus.Conflict,(await keys.RotateAsync(Actor,original.Id,30,Ct)).Status);
        Assert.Null(Assert.Single((await keys.ListAsync(Actor,null,100,Ct)).Keys!).RevokedAt);
        await store.SetEnabledAsync(Actor,sender,true,Ct);
        // Force a new-ID collision at the restricted SQL boundary, after provisional revocation.
        await using (var scope = await database.OpenAsync(tenant,Ct))
        {
            await using var command = new NpgsqlCommand("""
                SELECT rystem_api_key_rotate(@tenant,@actor,0::bigint,@old,@new,@digest,30)
                """,scope.Connection,scope.Transaction);
            var another = (await keys.IssueAsync(Actor,"Another",30,[grant],Ct)).Key!;
            command.Parameters.AddWithValue("tenant",tenant);
            command.Parameters.AddWithValue("actor",admin);
            command.Parameters.AddWithValue("old",original.Id);
            command.Parameters.AddWithValue("new",another.Id);
            command.Parameters.AddWithValue("digest",new byte[32]);
            Assert.Equal(DBNull.Value,await command.ExecuteScalarAsync(Ct));
            await scope.Transaction.CommitAsync(Ct);
        }
        Assert.Null(Assert.Single((await keys.ListAsync(Actor,null,100,Ct)).Keys!,x=>x.Id==original.Id).RevokedAt);
        await Execute($"UPDATE email_api_keys SET created_at=clock_timestamp()-interval '2 days',expires_at=clock_timestamp()-interval '1 day' WHERE id='{original.Id}'");
        Assert.Equal(DomainStatus.Conflict,(await keys.RotateAsync(Actor,original.Id,30,Ct)).Status);
        Assert.Equal(DomainStatus.Success,await keys.RevokeAsync(Actor,original.Id,Ct));
        await using var count = source.CreateCommand("SELECT count(*) FROM email_api_key_audit");
        Assert.Equal(3L,(long)(await count.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task Api_key_authentication_checks_secret_lifecycle_and_dedicated_role()
    {
        var keys = new PostgresApiKeyStore(database,new DomainAdmissionPolicy(allowTestDomains:true));
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var issued = await keys.IssueAsync(Actor,"Integration",30,[new("email.send",GrantTarget.Sender,sender)],Ct);
        var token = issued.Credential!.RevealOnce()!;
        var id = issued.Key!.Id;
        var authRole = "keyauth_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {authRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {authRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {authRole};
            """);
        try
        {
            var authConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath=schema,Username=authRole,Password=password }.ConnectionString;
            await using var auth = new PostgresApiKeyAuthenticationStore(authConnection);
            var service = new ApiKeyAuthenticationService(auth);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AuthenticateAsync(token,Ct));
            await auth.ValidateAsync(source,database,Ct);
            var result = await service.AuthenticateAsync(token,Ct);
            Assert.Equal(ApiKeyAuthenticationStatus.Success,result.Status);
            Assert.Equal(tenant,result.Identity!.TenantId);
            Assert.Equal(id,result.Identity.KeyId);
            Assert.DoesNotContain(token,JsonSerializer.Serialize(result),StringComparison.Ordinal);
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await service.AuthenticateAsync(token[..^1]+(token[^1]=='0'?'1':'0'),Ct)).Status);
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await service.AuthenticateAsync("malformed",Ct)).Status);
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await service.AuthenticateAsync(ApiKeyCredential.Generate().RevealOnce(),Ct)).Status);

            await Execute($"UPDATE tenants SET active=false WHERE id='{tenant}'");
            Assert.False(await auth.IsCurrentAsync(result.Identity,Ct));
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await service.AuthenticateAsync(token,Ct)).Status);
            await Execute($"UPDATE tenants SET active=true WHERE id='{tenant}'");
            var rotated = await keys.RotateAsync(Actor,id,30,Ct);
            Assert.Equal(DomainStatus.Success,rotated.Status);
            var newToken = rotated.Credential!.RevealOnce()!;
            Assert.False(await auth.IsCurrentAsync(result.Identity,Ct));
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await service.AuthenticateAsync(token,Ct)).Status);
            Assert.Equal(ApiKeyAuthenticationStatus.Success,(await service.AuthenticateAsync(newToken,Ct)).Status);
            await Execute($"UPDATE email_api_keys SET created_at=clock_timestamp()-interval '2 days',expires_at=clock_timestamp()-interval '1 day' WHERE id='{rotated.Key!.Id}'");
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await service.AuthenticateAsync(newToken,Ct)).Status);

            await using (var scope = await database.OpenAsync(tenant,Ct))
            {
                await using var denied = new NpgsqlCommand("SELECT * FROM rystem_api_key_auth_lookup(@id)",scope.Connection,scope.Transaction);
                denied.Parameters.AddWithValue("id",id);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await using (var db = new NpgsqlConnection(authConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied = new NpgsqlCommand("SELECT digest FROM email_api_keys",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT(digest) ON email_api_keys TO {authRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>auth.ValidateAsync(source,database,Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AuthenticateAsync(token,Ct));
        }
        finally { await Execute($"DROP OWNED BY {authRole}; DROP ROLE {authRole}"); }
    }

    [Fact]
    public async Task Api_key_authentication_budget_is_shared_bounded_and_recovers()
    {
        var authRole = "keyauth_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {authRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {authRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {authRole};
            UPDATE email_api_key_auth_budget SET started_at=clock_timestamp(),attempts=598;
            """);
        try
        {
            var authConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath=schema,Username=authRole,Password=password }.ConnectionString;
            await using var first = new PostgresApiKeyAuthenticationStore(authConnection);
            await using var second = new PostgresApiKeyAuthenticationStore(authConnection);
            await first.ValidateAsync(source,database,Ct);
            await second.ValidateAsync(source,database,Ct);
            var one = new ApiKeyAuthenticationService(first);
            var two = new ApiKeyAuthenticationService(second);
            var results = await Task.WhenAll(one.AuthenticateAsync(null,Ct),two.AuthenticateAsync("bad",Ct),
                one.AuthenticateAsync(ApiKeyCredential.Generate().RevealOnce(),Ct));
            Assert.Equal(2,results.Count(x=>x.Status==ApiKeyAuthenticationStatus.Invalid));
            Assert.Single(results,x=>x.Status==ApiKeyAuthenticationStatus.Throttled);
            Assert.Equal(ApiKeyAuthenticationStatus.Throttled,(await two.AuthenticateAsync(null,Ct)).Status);
            await Execute("UPDATE email_api_key_auth_budget SET started_at=clock_timestamp()-interval '61 seconds'");
            Assert.Equal(ApiKeyAuthenticationStatus.Invalid,(await one.AuthenticateAsync(null,Ct)).Status);
            await using var count = source.CreateCommand("SELECT attempts FROM email_api_key_auth_budget");
            Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
        }
        finally { await Execute($"DROP OWNED BY {authRole}; DROP ROLE {authRole}"); }
    }

    [Fact]
    public async Task Send_authorization_requires_current_exact_grant_and_version_fences()
    {
        var policy = new DomainAdmissionPolicy(allowTestDomains:true);
        var keys = new PostgresApiKeyStore(database,policy);
        var groups = new PostgresSenderGroupStore(database,policy);
        var sender = (await store.CreateAsync(Actor,domain,"Sales@mail.test",Ct)).Sender!.Identity.Id;
        var otherSender = (await store.CreateAsync(Actor,domain,"other@mail.test",Ct)).Sender!.Identity.Id;
        var group = (await groups.CreateAsync(Actor,"Operations",Ct)).Group!.Id;
        Assert.Equal(DomainStatus.Success,(await groups.SetMemberAsync(Actor,group,0,sender,true,Ct)).Status);
        var direct = (await keys.IssueAsync(Actor,"Direct",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var grouped = (await keys.IssueAsync(Actor,"Grouped",30,[new("email.send",GrantTarget.Group,group)],Ct)).Key!;
        var both = (await keys.IssueAsync(Actor,"Both",30,[new("email.send",GrantTarget.Sender,sender),new("email.send",GrantTarget.Group,group)],Ct)).Key!;
        // These are trusted server-side identities; credential authentication itself is covered by #70 tests.
        var directIdentity = new AuthenticatedApiKey(tenant,direct.Id,direct.ExpiresAt);
        var groupIdentity = new AuthenticatedApiKey(tenant,grouped.Id,grouped.ExpiresAt);
        var bothIdentity = new AuthenticatedApiKey(tenant,both.Id,both.ExpiresAt);
        var sendRole = "keysend_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {sendRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {sendRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_send_snapshot(uuid,uuid,uuid),
                rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {sendRole};
            """);
        try
        {
            var sendConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath=schema,Username=sendRole,Password=password }.ConnectionString;
            await using var authorization = new PostgresApiKeySendAuthorizationStore(sendConnection);
            var service = new ApiKeySendAuthorizationService(authorization,policy);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AuthorizeAsync(directIdentity,sender,"Sales@mail.test",Ct));
            await authorization.ValidateAsync(source,database,Ct);
            var directFence = (await service.AuthorizeAsync(directIdentity,sender,"Sales@MAIL.TEST",Ct))!;
            var groupFence = (await service.AuthorizeAsync(groupIdentity,sender,"Sales@mail.test",Ct))!;
            var bothFence = (await service.AuthorizeAsync(bothIdentity,sender,"Sales@mail.test",Ct))!;
            Assert.Null(directFence.GroupId);
            Assert.Equal(group,groupFence.GroupId);
            Assert.Null(bothFence.GroupId);
            Assert.True(await service.IsCurrentAsync(directFence,Ct));
            Assert.True(await service.IsCurrentAsync(groupFence,Ct));
            Assert.Null(await service.AuthorizeAsync(directIdentity,sender,"sales@mail.test",Ct));
            Assert.Null(await service.AuthorizeAsync(directIdentity,otherSender,"other@mail.test",Ct));
            Assert.Null(await service.AuthorizeAsync(groupIdentity,otherSender,"other@mail.test",Ct));
            Assert.Null(await service.AuthorizeAsync(directIdentity with {TenantId=foreignTenant},sender,"Sales@mail.test",Ct));
            Assert.Null(await new ApiKeySendAuthorizationService(authorization,new DomainAdmissionPolicy()).AuthorizeAsync(directIdentity,sender,"Sales@mail.test",Ct));

            Assert.Equal(DomainStatus.Success,(await groups.SetMemberAsync(Actor,group,1,sender,false,Ct)).Status);
            Assert.False(await service.IsCurrentAsync(groupFence,Ct));
            Assert.Null(await service.AuthorizeAsync(groupIdentity,sender,"Sales@mail.test",Ct));
            Assert.True(await service.IsCurrentAsync(bothFence,Ct));
            Assert.Equal(DomainStatus.Success,(await groups.SetMemberAsync(Actor,group,2,sender,true,Ct)).Status);
            Assert.False(await service.IsCurrentAsync(groupFence,Ct));
            var newGroupFence = (await service.AuthorizeAsync(groupIdentity,sender,"Sales@mail.test",Ct))!;
            Assert.Equal(DomainStatus.Success,(await groups.SetEnabledAsync(Actor,group,3,false,Ct)).Status);
            Assert.False(await service.IsCurrentAsync(newGroupFence,Ct));
            Assert.True(await service.IsCurrentAsync(bothFence,Ct));

            await store.SetEnabledAsync(Actor,sender,false,Ct);
            Assert.False(await service.IsCurrentAsync(directFence,Ct));
            await store.SetEnabledAsync(Actor,sender,true,Ct);
            Assert.False(await service.IsCurrentAsync(directFence,Ct));
            var senderFence = (await service.AuthorizeAsync(directIdentity,sender,"Sales@mail.test",Ct))!;
            await Execute($"UPDATE tenants SET active=false WHERE id='{tenant}'; UPDATE tenants SET active=true WHERE id='{tenant}'");
            Assert.False(await service.IsCurrentAsync(senderFence,Ct));
            var tenantFence = (await service.AuthorizeAsync(directIdentity,sender,"Sales@mail.test",Ct))!;
            // A DNS refresh moves only the verification version; losing and regaining the proof is a real change.
            await Execute($"UPDATE email_domains SET verification_version=verification_version+1 WHERE id='{domain}'");
            Assert.True(await service.IsCurrentAsync(tenantFence,Ct));
            await Execute($"UPDATE email_domains SET verified_until=NULL WHERE id='{domain}'; UPDATE email_domains SET verified_until=clock_timestamp()+interval '1 hour' WHERE id='{domain}'");
            Assert.False(await service.IsCurrentAsync(tenantFence,Ct));
            var domainFence = (await service.AuthorizeAsync(directIdentity,sender,"Sales@mail.test",Ct))!;
            await keys.RevokeAsync(Actor,direct.Id,Ct);
            Assert.False(await service.IsCurrentAsync(domainFence,Ct));
            Assert.Null(await service.AuthorizeAsync(directIdentity,sender,"Sales@mail.test",Ct));
            await Execute($"UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 second' WHERE id='{domain}'");
            Assert.Null(await service.AuthorizeAsync(bothIdentity,sender,"Sales@mail.test",Ct));
            await using (var db = new NpgsqlConnection(sendConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied = new NpgsqlCommand("SELECT * FROM rystem_api_key_auth_lookup(@id)",db);
                denied.Parameters.AddWithValue("id",direct.Id);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT(digest) ON email_api_keys TO {sendRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>authorization.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {sendRole}; DROP ROLE {sendRole}"); }
    }

    [Fact]
    public async Task Send_admission_is_atomic_across_keys_and_tenant_and_rechecks_fences()
    {
        var policy = new DomainAdmissionPolicy(allowTestDomains:true);
        var keys = new PostgresApiKeyStore(database,policy);
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var firstKey = (await keys.IssueAsync(Actor,"First",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var secondKey = (await keys.IssueAsync(Actor,"Second",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var foreignActor = new MembershipActor(foreignTenant,otherAdmin,0);
        var foreignSender = (await store.CreateAsync(foreignActor,foreignDomain,"b@other.test",Ct)).Sender!.Identity.Id;
        var foreignKey = (await keys.IssueAsync(foreignActor,"Foreign",30,[new("email.send",GrantTarget.Sender,foreignSender)],Ct)).Key!;
        // Initial versions are zero for newly created direct sender grants.
        var firstFence = new ApiKeySendFence(tenant,firstKey.Id,sender,domain,"a@mail.test","mail.test",0,0,0,null,null);
        var secondFence = firstFence with {KeyId=secondKey.Id};
        var foreignFence = new ApiKeySendFence(foreignTenant,foreignKey.Id,foreignSender,foreignDomain,"b@other.test","other.test",0,0,0,null,null);
        var quotaRole = "keyquota_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {quotaRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {quotaRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_send_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {quotaRole};
            """);
        try
        {
            var quotaConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath=schema,Username=quotaRole,Password=password }.ConnectionString;
            await using var first = new PostgresSendAdmissionStore(quotaConnection);
            await using var second = new PostgresSendAdmissionStore(quotaConnection);
            var one = new SendAdmissionService(first,policy);
            var two = new SendAdmissionService(second,policy);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>one.ReserveAsync(firstFence,Ct));
            await first.ValidateAsync(source,database,Ct);
            await second.ValidateAsync(source,database,Ct);
            Assert.Equal(SendAdmissionStatus.Denied,await one.ReserveAsync(firstFence with {SenderVersion=1},Ct));
            Assert.Equal(SendAdmissionStatus.Denied,await one.ReserveAsync(firstFence with {TenantId=foreignTenant},Ct));
            Assert.Equal(SendAdmissionStatus.Denied,await new SendAdmissionService(first,new DomainAdmissionPolicy()).ReserveAsync(firstFence,Ct));
            Assert.Equal(SendAdmissionStatus.Reserved,await one.ReserveAsync(firstFence,Ct));
            await Execute($"UPDATE email_send_tenant_budget SET attempts=198,started_at=clock_timestamp() WHERE tenant_id='{tenant}'; UPDATE email_send_key_budget SET attempts=59,started_at=clock_timestamp() WHERE key_id='{firstKey.Id}'");
            var race = await Task.WhenAll(one.ReserveAsync(firstFence,Ct),two.ReserveAsync(firstFence,Ct));
            Assert.Single(race,x=>x==SendAdmissionStatus.Reserved);
            Assert.Single(race,x=>x==SendAdmissionStatus.Throttled);
            Assert.Equal(SendAdmissionStatus.Reserved,await two.ReserveAsync(secondFence,Ct));
            Assert.Equal(SendAdmissionStatus.Throttled,await one.ReserveAsync(secondFence,Ct));
            Assert.Equal(SendAdmissionStatus.Reserved,await one.ReserveAsync(foreignFence,Ct));
            await using (var count = source.CreateCommand($"SELECT attempts FROM email_send_key_budget WHERE key_id='{secondKey.Id}'"))
                Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
            await Execute($"UPDATE email_send_tenant_budget SET started_at=clock_timestamp()-interval '61 seconds' WHERE tenant_id='{tenant}'; UPDATE email_send_key_budget SET started_at=clock_timestamp()-interval '61 seconds' WHERE tenant_id='{tenant}'");
            Assert.Equal(SendAdmissionStatus.Reserved,await one.ReserveAsync(firstFence,Ct));
            await keys.RevokeAsync(Actor,firstKey.Id,Ct);
            Assert.Equal(SendAdmissionStatus.Denied,await one.ReserveAsync(firstFence,Ct));
            await using (var count = source.CreateCommand($"SELECT attempts FROM email_send_tenant_budget WHERE tenant_id='{tenant}'"))
                Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
            await using (var db = new NpgsqlConnection(quotaConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied = new NpgsqlCommand("SELECT * FROM email_send_key_budget",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT ON email_send_key_budget TO {quotaRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {quotaRole}; DROP ROLE {quotaRole}"); }
    }

    [Fact]
    public async Task Api_key_ingress_budget_is_bounded_shared_and_recovers()
    {
        var ingressRole = "keyingress_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {ingressRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {ingressRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_ingress_reserve(integer) TO {ingressRole};
            INSERT INTO email_api_key_ingress_budget VALUES (12,clock_timestamp(),29);
            """);
        try
        {
            var ingressConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath=schema,Username=ingressRole,Password=password }.ConnectionString;
            await using var first = new PostgresApiKeyIngressStore(ingressConnection);
            await using var second = new PostgresApiKeyIngressStore(ingressConnection);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ReserveAsync(12,Ct));
            await first.ValidateAsync(source,database,Ct);
            await second.ValidateAsync(source,database,Ct);
            var race = await Task.WhenAll(first.ReserveAsync(12,Ct),second.ReserveAsync(12,Ct));
            Assert.Single(race,x=>x);
            Assert.Single(race,x=>!x);
            Assert.False(await first.ReserveAsync(12,Ct));
            Assert.True(await second.ReserveAsync(13,Ct));
            Assert.False(await second.ReserveAsync(-1,Ct));
            Assert.False(await second.ReserveAsync(4097,Ct));
            Assert.True(await first.ReserveAsync(4096,Ct));
            await Execute("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp()-interval '61 seconds' WHERE bucket=12");
            Assert.True(await first.ReserveAsync(12,Ct));
            await using (var count = source.CreateCommand("SELECT attempts FROM email_api_key_ingress_budget WHERE bucket=12"))
                Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
            await using (var db = new NpgsqlConnection(ingressConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied = new NpgsqlCommand("SELECT * FROM email_api_key_ingress_budget",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
                await using var invalid = new NpgsqlCommand("SELECT rystem_api_key_ingress_reserve(4097)",db);
                Assert.Equal(false,await invalid.ExecuteScalarAsync(Ct));
            }
            await Execute($"GRANT SELECT ON email_api_key_ingress_budget TO {ingressRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {ingressRole}; DROP ROLE {ingressRole}"); }
    }

    [Fact]
    public async Task Outbox_enqueue_is_idempotent_and_charges_quota_only_for_new_messages()
    {
        var policy = new DomainAdmissionPolicy(allowTestDomains:true);
        var keys = new PostgresApiKeyStore(database,policy);
        var sender = (await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key = (await keys.IssueAsync(Actor,"First",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var secondKey = (await keys.IssueAsync(Actor,"Second",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var fence = new ApiKeySendFence(tenant,key.Id,sender,domain,"a@mail.test","mail.test",0,0,0,null,null);
        var submission = EmailSubmission.TryCreate(sender,"a@mail.test",["b@example.net"],"Subject","Body","same-key")!;
        var changed = EmailSubmission.TryCreate(sender,"a@mail.test",["b@example.net"],"Subject","Different","same-key")!;
        var fresh = EmailSubmission.TryCreate(sender,"a@mail.test",["b@example.net"],"Subject","Body","new-key")!;
        var outboxRole = "outbox_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {outboxRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {outboxRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {outboxRole};
            """);
        try
        {
            var outboxConnection = new NpgsqlConnectionStringBuilder(connection) { SearchPath=schema,Username=outboxRole,Password=password }.ConnectionString;
            await using var first = new PostgresEmailOutboxStore(outboxConnection);
            await using var second = new PostgresEmailOutboxStore(outboxConnection);
            var one = new EmailOutboxService(first,policy);
            var two = new EmailOutboxService(second,policy);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>one.EnqueueAsync(fence,submission,Ct));
            await first.ValidateAsync(source,database,Ct);
            await second.ValidateAsync(source,database,Ct);
            Assert.Equal(OutboxEnqueueStatus.Denied,(await one.EnqueueAsync(fence with {TenantId=foreignTenant},submission,Ct)).Status);
            Assert.Equal(OutboxEnqueueStatus.Denied,(await one.EnqueueAsync(fence with {SenderVersion=1},submission,Ct)).Status);
            Assert.Equal(OutboxEnqueueStatus.Denied,(await new EmailOutboxService(first,new DomainAdmissionPolicy()).EnqueueAsync(fence,submission,Ct)).Status);
            var race = await Task.WhenAll(one.EnqueueAsync(fence,submission,Ct),two.EnqueueAsync(fence,submission,Ct));
            var created = Assert.Single(race,x=>x.Status==OutboxEnqueueStatus.Enqueued);
            var duplicate = Assert.Single(race,x=>x.Status==OutboxEnqueueStatus.Duplicate);
            Assert.NotNull(created.MessageId);
            Assert.Equal(created.MessageId,duplicate.MessageId);
            Assert.Equal(OutboxEnqueueStatus.Conflict,(await one.EnqueueAsync(fence,changed,Ct)).Status);
            await using (var count = source.CreateCommand("SELECT count(*) FROM email_outbox"))
                Assert.Equal(1L,(long)(await count.ExecuteScalarAsync(Ct))!);
            await using (var count = source.CreateCommand($"SELECT attempts FROM email_send_key_budget WHERE key_id='{key.Id}'"))
                Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
            // Force an insertion failure after quota reservation; transaction must undo the charge.
            await Execute("ALTER TABLE email_outbox ADD CONSTRAINT test_reject_new CHECK (idempotency_key<>'new-key')");
            await Assert.ThrowsAsync<PostgresException>(()=>one.EnqueueAsync(fence,fresh,Ct));
            await Execute("ALTER TABLE email_outbox DROP CONSTRAINT test_reject_new");
            await using (var count = source.CreateCommand($"SELECT attempts FROM email_send_key_budget WHERE key_id='{key.Id}'"))
                Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
            await Execute($"UPDATE email_send_key_budget SET started_at=clock_timestamp(),attempts=60 WHERE key_id='{key.Id}'");
            Assert.Equal(OutboxEnqueueStatus.Throttled,(await one.EnqueueAsync(fence,fresh,Ct)).Status);
            Assert.Equal(created.MessageId,(await one.EnqueueAsync(fence,submission,Ct)).MessageId);
            var separate = await one.EnqueueAsync(fence with {KeyId=secondKey.Id},submission,Ct);
            Assert.Equal(OutboxEnqueueStatus.Enqueued,separate.Status);
            Assert.NotEqual(created.MessageId,separate.MessageId);
            await keys.RevokeAsync(Actor,key.Id,Ct);
            Assert.Equal(OutboxEnqueueStatus.Denied,(await one.EnqueueAsync(fence,submission,Ct)).Status);
            await using (var count = source.CreateCommand($"SELECT attempts FROM email_send_tenant_budget WHERE tenant_id='{tenant}'"))
                Assert.Equal(2,(int)(await count.ExecuteScalarAsync(Ct))!);
            await using (var db = new NpgsqlConnection(outboxConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied = new NpgsqlCommand("SELECT text_body FROM email_outbox",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT ON email_outbox TO {outboxRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {outboxRole}; DROP ROLE {outboxRole}"); }
    }

    [Fact]
    public async Task Outbox_worker_leases_are_exclusive_and_never_retry_ambiguous_handoff()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Worker",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        async Task<Guid> Enqueue(string idempotency)
        {
            var submission=EmailSubmission.TryCreate(sender,"a@mail.test",["b@example.net"],"Subject",
                textBody:null,htmlBody:"<p>HTML worker content</p>",idempotencyKey:idempotency)!;
            await using var cmd=source.CreateCommand("""
                SELECT message_id FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                    0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,@idempotency,@fingerprint,
                    ARRAY['b@example.net'],'Subject',NULL::text,'<p>HTML worker content</p>',2,NULL,NULL,NULL)
                """);
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",key.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("idempotency",idempotency);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            return (Guid)(await cmd.ExecuteScalarAsync(Ct))!;
        }
        async Task<string> State(Guid id)
        {
            await using var cmd=source.CreateCommand("SELECT state FROM email_outbox WHERE id=@id");
            cmd.Parameters.AddWithValue("id",id);
            return (string)(await cmd.ExecuteScalarAsync(Ct))!;
        }
        var id=await Enqueue("first");
        var roleName="worker_"+Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {roleName} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {roleName};
            GRANT EXECUTE ON FUNCTION {Mail.DeliveryLab.WorkerFunctions} TO {roleName};
            """);
        try
        {
            var connectionString=new NpgsqlConnectionStringBuilder(connection) {SearchPath=schema,Username=roleName,Password=password}.ConnectionString;
            await using var first=new PostgresDeliveryStore(connectionString);
            await using var second=new PostgresDeliveryStore(connectionString);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ClaimAsync(Kinds,Ct));
            await first.ValidateAsync(source,database,Ct);
            await second.ValidateAsync(source,database,Ct);
            await using (var removed=source.CreateCommand("SELECT to_regprocedure('rystem_api_key_outbox_worker_claim()') IS NULL"))
                Assert.Equal(true,await removed.ExecuteScalarAsync(Ct));
            Task<bool> Complete(DeliveryLease claimed,RecipientState state) =>
                first.CompleteAsync(claimed.Reference,[new(1,state)],null,TimeSpan.FromMinutes(1),Ct);
            async Task<Guid?> Begin(DeliveryLease claimed,DkimHandoffRevision revision) =>
                (await first.BeginAsync(claimed.Reference,revision,0,Ct))?.FeedbackToken;
            async Task Recover(Guid message,string column)
            {
                await Execute($"UPDATE email_outbox_deliveries SET {column}=clock_timestamp()-interval '1 second' WHERE message_id='{message}'");
                Assert.Null(await second.ClaimAsync(Kinds,Ct));
            }
            var claims=await Task.WhenAll(first.ClaimAsync(Kinds,Ct),second.ClaimAsync(Kinds,Ct));
            var lease=Assert.Single(claims,x=>x is not null)!;
            Assert.Equal(id,lease.Reference.MessageId);
            Assert.Equal(1,lease.Attempts);
            Assert.Null(lease.Message.Submission.TextBody);
            Assert.Equal("<p>HTML worker content</p>",lease.Message.Submission.HtmlBody);
            Assert.DoesNotContain("b@example.net",JsonSerializer.Serialize(lease),StringComparison.Ordinal);
            Assert.False(await Complete(lease,RecipientState.Accepted));
            Assert.True(await Complete(lease,RecipientState.Deferred));
            Assert.False(await Complete(lease,RecipientState.Deferred));
            Assert.Null(await second.ClaimAsync(Kinds,Ct));
            await Execute($"UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp()-interval '1 second' WHERE message_id='{id}'");
            var retry=(await second.ClaimAsync(Kinds,Ct))!;
            Assert.Equal(2,retry.Attempts);
            Assert.NotEqual(lease.Reference.LeaseId,retry.Reference.LeaseId);
            Assert.Null(await Begin(lease,SigningRevision));
            Assert.Null(await Begin(retry,SigningRevision with {TenantId=foreignTenant}));
            Assert.Null(await Begin(retry,SigningRevision with {KeyId=Guid.NewGuid()}));
            Assert.Null(await Begin(retry,SigningRevision with {PublicationVersion=1}));
            Assert.Equal("leased",await State(id));
            // Simulate publication refresh after signing; the same signed revision must not begin.
            await Execute($"UPDATE email_dkim_keys SET publication_version=1 WHERE id='{signingKey}'");
            Assert.Null(await Begin(retry,SigningRevision));
            Assert.Equal("leased",await State(id));
            var feedbackToken=await Begin(retry,SigningRevision with {PublicationVersion=1});
            Assert.NotNull(feedbackToken);
            Assert.NotEqual(id,feedbackToken.Value);
            Assert.NotEqual(retry.Reference.LeaseId,feedbackToken.Value);
            await using (var early=source.CreateCommand($"SELECT count(*)::int FROM rystem_api_key_feedback_resolve('{feedbackToken}')"))
                Assert.Equal(0,(int)(await early.ExecuteScalarAsync(Ct))!);
            Assert.Null(await Begin(retry,SigningRevision with {PublicationVersion=1}));
            // Advance rather than roll back the revision in the rest of the test.
            await Execute($"UPDATE email_dkim_keys SET publication_version=2 WHERE id='{signingKey}'");
            Assert.Null(await Begin(retry,SigningRevision));
            Assert.False(await first.ReleaseAsync(retry.Reference,TimeSpan.Zero,Ct));
            Assert.True(await Complete(retry,RecipientState.Accepted));
            Assert.Equal("sent",await State(id));
            var resolverRole="feedback_"+Guid.NewGuid().ToString("N");
            await Execute($"""
                CREATE ROLE {resolverRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {schema} TO {resolverRole};
                GRANT EXECUTE ON FUNCTION rystem_api_key_feedback_resolve(uuid) TO {resolverRole};
                """);
            try
            {
                var resolverConnection=new NpgsqlConnectionStringBuilder(connection)
                    {SearchPath=schema,Username=resolverRole,Password=password}.ConnectionString;
                await using var resolver=new PostgresFeedbackCorrelationStore(resolverConnection);
                await Assert.ThrowsAsync<InvalidOperationException>(()=>resolver.ResolveAsync(feedbackToken.Value,Ct));
                await resolver.ValidateAsync(source,database,Ct);
                Assert.Null(await resolver.ResolveAsync(id,Ct));
                Assert.Null(await resolver.ResolveAsync(Guid.NewGuid(),Ct));
                var resolved=await resolver.ResolveAsync(feedbackToken.Value,Ct);
                Assert.NotNull(resolved);
                Assert.Equal(tenant,resolved.TenantId);
                Assert.Equal(id,resolved.MessageId);
                Assert.Equal("b@example.net",Assert.Single(resolved.Recipients));
                Assert.DoesNotContain("b@example.net",JsonSerializer.Serialize(resolved),StringComparison.Ordinal);
                await Execute($"UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days' WHERE id='{id}'");
                Assert.Null(await resolver.ResolveAsync(feedbackToken.Value,Ct));
                await using (var retention=source.CreateCommand("SELECT * FROM rystem_api_key_outbox_retention()"))
                    await retention.ExecuteNonQueryAsync(Ct);
                await using (var scrubbed=source.CreateCommand($"SELECT d.return_path_token IS NULL AND e.payload_purged_at IS NOT NULL FROM email_outbox e JOIN email_outbox_deliveries d ON d.message_id=e.id WHERE e.id='{id}'"))
                    Assert.Equal(true,await scrubbed.ExecuteScalarAsync(Ct));
                Assert.Null(await resolver.ResolveAsync(feedbackToken.Value,Ct));
                await Execute($"GRANT SELECT ON email_outbox TO {resolverRole}");
                await Assert.ThrowsAsync<InvalidOperationException>(()=>resolver.ValidateAsync(source,database,Ct));
            }
            finally { await Execute($"DROP OWNED BY {resolverRole}; DROP ROLE {resolverRole}"); }

            var ambiguous=await Enqueue("ambiguous");
            var active=(await first.ClaimAsync(Kinds,Ct))!;
            Assert.Equal(ambiguous,active.Reference.MessageId);
            Assert.NotNull(await Begin(active,SigningRevision with {PublicationVersion=2}));
            await Recover(ambiguous,"lease_until");
            Assert.Equal("uncertain",await State(ambiguous));
            Assert.False(await Complete(active,RecipientState.Accepted));

            // There is no attempt limit; the retry window ends the message.
            var expired=await Enqueue("expired");
            await Execute($"UPDATE email_outbox_deliveries SET attempts=40 WHERE message_id='{expired}'");
            var final=(await first.ClaimAsync(Kinds,Ct))!;
            Assert.Equal(41,final.Attempts);
            Assert.True(await Complete(final,RecipientState.Deferred));
            Assert.Equal("pending",await State(expired));
            await Recover(expired,"expires_at");
            Assert.Equal("failed",await State(expired));

            var revoked=await Enqueue("revoked");
            var revokedLease=(await first.ClaimAsync(Kinds,Ct))!;
            await keys.RevokeAsync(Actor,key.Id,Ct);
            Assert.Null(await Begin(revokedLease,SigningRevision with {PublicationVersion=2}));
            Assert.Equal("failed",await State(revoked));
            await using (var db=new NpgsqlConnection(connectionString))
            {
                await db.OpenAsync(Ct);
                await using var denied=new NpgsqlCommand("SELECT text_body FROM email_outbox",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT ON email_outbox TO {roleName}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {roleName}; DROP ROLE {roleName}"); }
    }

    [Fact]
    public async Task Suppression_blocks_new_enqueue_and_previously_queued_handoff_without_charging_quota()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Suppression",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        await Execute($"""
            GRANT EXECUTE ON FUNCTION rystem_api_key_suppression_add(uuid,uuid,bigint,text),
                rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer) TO {role};
            """);
        var suppressions=new PostgresRecipientSuppressionStore(database);
        async Task<(int Status,Guid? Id)> Enqueue(string idempotency,string recipient)
        {
            var submission=EmailSubmission.TryCreate(sender,"a@mail.test",[recipient],"Subject","Body",idempotency)!;
            await using var cmd=source.CreateCommand("""
                SELECT * FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                    0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,@idempotency,@fingerprint,
                    @recipients,'Subject','Body',NULL::text,1,NULL,NULL,NULL)
                """);
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",key.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("idempotency",idempotency);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            cmd.Parameters.AddWithValue("recipients",submission.Recipients.ToArray());
            await using var reader=await cmd.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            return (reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetGuid(1));
        }
        var original=await Enqueue("original","Person@example.net");
        Assert.Equal(1,original.Status);
        Assert.Equal(DomainStatus.Invalid,await suppressions.AddAsync(Actor,"invalid",Ct));
        Assert.Equal(DomainStatus.Forbidden,await suppressions.AddAsync(Actor with {Version=1},"person@example.net",Ct));
        Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(Actor,"PERSON@EXAMPLE.NET",Ct));
        Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(Actor,"person@example.net",Ct));
        var entry=Assert.Single((await suppressions.ListAsync(Actor,null,100,Ct)).Entries!);
        Assert.Equal("person@example.net",entry.Address);
        Assert.Equal(admin,entry.ActorId);
        Assert.Empty((await suppressions.ListAsync(new(foreignTenant,otherAdmin,0),null,100,Ct)).Entries!);
        Assert.Empty((await suppressions.ListAsync(Actor,entry.Address,100,Ct)).Entries!);
        Assert.DoesNotContain(entry.Address,JsonSerializer.Serialize(entry),StringComparison.Ordinal);
        Assert.Equal((6,(Guid?)null),await Enqueue("blocked","Person@example.net"));
        Assert.Equal((2,original.Id),await Enqueue("original","Person@example.net"));
        await using (var count=source.CreateCommand($"SELECT attempts FROM email_send_key_budget WHERE key_id='{key.Id}'"))
            Assert.Equal(1,(int)(await count.ExecuteScalarAsync(Ct))!);
        var (delivery,leaseId)=await ClaimRawAsync();
        await using (var begin=source.CreateCommand("SELECT * FROM rystem_delivery_begin(@tenant,@message,@delivery,@lease,@key,0::bigint,0::bigint,0::bigint)"))
        {
            begin.Parameters.AddWithValue("tenant",tenant);
            begin.Parameters.AddWithValue("message",original.Id!.Value);
            begin.Parameters.AddWithValue("delivery",delivery);
            begin.Parameters.AddWithValue("lease",leaseId);
            begin.Parameters.AddWithValue("key",signingKey);
            Assert.Null(await begin.ExecuteScalarAsync(Ct));
        }
        await using (var state=source.CreateCommand($"SELECT failure_code FROM email_outbox WHERE id='{original.Id}'"))
            Assert.Equal("recipient_suppressed",await state.ExecuteScalarAsync(Ct));
        await using var scope=await database.OpenAsync(tenant,Ct);
        await using var denied=new NpgsqlCommand("SELECT address FROM email_recipient_suppressions",scope.Connection,scope.Transaction);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
            (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
    }

    [Fact]
    public async Task Outbox_status_is_metadata_only_and_restricted_to_current_own_key()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Status",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var sibling=(await keys.IssueAsync(Actor,"Sibling",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var submission=EmailSubmission.TryCreate(sender,"a@mail.test",["private@example.net"],"Private subject","Private body","private-idempotency")!;
        Guid messageId;
        await using (var command=source.CreateCommand("""
            SELECT message_id FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,'private-idempotency',@fingerprint,
                ARRAY['private@example.net'],'Private subject','Private body',NULL::text,1,NULL,NULL,NULL)
            """))
        {
            command.Parameters.AddWithValue("tenant",tenant);
            command.Parameters.AddWithValue("key",key.Id);
            command.Parameters.AddWithValue("sender",sender);
            command.Parameters.AddWithValue("domain",domain);
            command.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            messageId=(Guid)(await command.ExecuteScalarAsync(Ct))!;
        }

        var statusRole="outboxstatus_"+Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {statusRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {statusRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {statusRole};
            """);
        try
        {
            var statusConnection=new NpgsqlConnectionStringBuilder(connection)
                {SearchPath=schema,Username=statusRole,Password=password}.ConnectionString;
            await using var statusStore=new PostgresOutboxStatusStore(statusConnection);
            var service=new OutboxStatusService(statusStore);
            var identity=new AuthenticatedApiKey(tenant,key.Id,key.ExpiresAt);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.ReadAsync(identity,messageId,Ct));
            await statusStore.ValidateAsync(source,database,Ct);
            var pending=(await service.ReadAsync(identity,messageId,Ct))!;
            Assert.Equal(messageId,pending.MessageId);
            Assert.Equal(OutboxMessageState.Pending,pending.State);
            Assert.Equal(0,pending.AttemptCount);
            Assert.Null(pending.CompletedAt);
            Assert.Null(pending.Failure);
            Assert.Null(await service.ReadAsync(identity,Guid.NewGuid(),Ct));
            Assert.Null(await service.ReadAsync(identity,Guid.Empty,Ct));
            Assert.Null(await service.ReadAsync(identity with {TenantId=foreignTenant},messageId,Ct));
            Assert.Null(await service.ReadAsync(identity with {KeyId=sibling.Id},messageId,Ct));

            var (delivery,leaseId)=await ClaimRawAsync();
            var leased=(await service.ReadAsync(identity,messageId,Ct))!;
            Assert.Equal(OutboxMessageState.Leased,leased.State);
            Assert.Equal(1,leased.AttemptCount);
            var serialized=JsonSerializer.Serialize(leased);
            foreach (var secret in new[] {"private@example.net","Private subject","Private body","private-idempotency",leaseId.ToString()})
                Assert.DoesNotContain(secret,serialized,StringComparison.OrdinalIgnoreCase);
            await using (var begin=source.CreateCommand("SELECT * FROM rystem_delivery_begin(@tenant,@message,@delivery,@lease,@key,0::bigint,0::bigint,0::bigint)"))
            {
                begin.Parameters.AddWithValue("tenant",tenant);
                begin.Parameters.AddWithValue("message",messageId);
                begin.Parameters.AddWithValue("delivery",delivery);
                begin.Parameters.AddWithValue("lease",leaseId);
                begin.Parameters.AddWithValue("key",signingKey);
                Assert.IsType<Guid>(await begin.ExecuteScalarAsync(Ct));
            }
            Assert.Equal(OutboxMessageState.HandingOff,(await service.ReadAsync(identity,messageId,Ct))!.State);
            await using (var complete=source.CreateCommand("SELECT rystem_delivery_complete(@tenant,@message,@delivery,@lease,ARRAY[1],ARRAY[1],ARRAY[250],ARRAY['2.0.0'],NULL,0)"))
            {
                complete.Parameters.AddWithValue("tenant",tenant);
                complete.Parameters.AddWithValue("message",messageId);
                complete.Parameters.AddWithValue("delivery",delivery);
                complete.Parameters.AddWithValue("lease",leaseId);
                Assert.Equal(true,await complete.ExecuteScalarAsync(Ct));
            }
            var accepted=(await service.ReadAsync(identity,messageId,Ct))!;
            Assert.Equal(OutboxMessageState.AcceptedByTransport,accepted.State);
            Assert.NotNull(accepted.CompletedAt);
            Assert.Equal(pending.CreatedAt,accepted.CreatedAt);
            Assert.Null(accepted.Failure);

            await Execute($"UPDATE tenants SET active=false WHERE id='{tenant}'");
            Assert.Null(await service.ReadAsync(identity,messageId,Ct));
            await Execute($"UPDATE tenants SET active=true WHERE id='{tenant}'");
            Assert.NotNull(await service.ReadAsync(identity,messageId,Ct));
            var rotation=await keys.RotateAsync(Actor,key.Id,30,Ct);
            Assert.Equal(DomainStatus.Success,rotation.Status);
            Assert.Null(await service.ReadAsync(identity,messageId,Ct));
            Assert.Null(await service.ReadAsync(new(tenant,rotation.Key!.Id,rotation.Key.ExpiresAt),messageId,Ct));
            await using (var db=new NpgsqlConnection(statusConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied=new NpgsqlCommand("SELECT text_body FROM email_outbox",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
                await using var claim=new NpgsqlCommand("SELECT * FROM rystem_delivery_claim(ARRAY[1,2])",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>claim.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT ON email_outbox TO {statusRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>statusStore.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {statusRole}; DROP ROLE {statusRole}"); }
    }

    [Fact]
    public async Task Trusted_bounce_feedback_is_monotonic_scoped_and_suppresses_hard_recipient()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Bounce",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        async Task<(int Status,Guid? Id)> Enqueue(string idempotency,string[] recipients)
        {
            var submission=EmailSubmission.TryCreate(sender,"a@mail.test",recipients,"Subject","Body",idempotency)!;
            await using var cmd=source.CreateCommand("""
                SELECT * FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                    0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,@idempotency,@fingerprint,
                    @recipients,'Subject','Body',NULL::text,1,NULL,NULL,NULL)
                """);
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",key.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("idempotency",idempotency);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            cmd.Parameters.AddWithValue("recipients",recipients);
            await using var reader=await cmd.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            return (reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetGuid(1));
        }
        var original=await Enqueue("original",["Person@example.net","second@example.net","overflow@example.net"]);
        Assert.Equal(1,original.Status);
        var id=original.Id!.Value;
        var bounceRole="bounce_"+Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {bounceRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {bounceRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_bounce_record(uuid,uuid,text,integer) TO {bounceRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_suppression_add(uuid,uuid,bigint,text),
                rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer) TO {role};
            """);
        try
        {
            var bounceConnection=new NpgsqlConnectionStringBuilder(connection)
                {SearchPath=schema,Username=bounceRole,Password=password}.ConnectionString;
            await using var bounceStore=new PostgresRecipientBounceStore(bounceConnection);
            var feedback=new RecipientBounceService(bounceStore);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>feedback.RecordAsync(tenant,id,"Person@example.net",RecipientBounceKind.Hard,Ct));
            await bounceStore.ValidateAsync(source,database,Ct);
            Assert.Equal(BounceRecordStatus.Denied,await feedback.RecordAsync(tenant,id,"Person@example.net",RecipientBounceKind.Hard,Ct));
            // Simulate completed SMTP acceptance, never treat an actual pending message as bounced.
            await Execute($"UPDATE email_outbox SET state='sent',attempt_count=1,completed_at=clock_timestamp() WHERE id='{id}'");
            await Execute($"UPDATE email_outbox_recipients SET state='accepted' WHERE message_id='{id}'");
            Assert.Equal(BounceRecordStatus.Denied,await feedback.RecordAsync(foreignTenant,id,"Person@example.net",RecipientBounceKind.Hard,Ct));
            Assert.Equal(BounceRecordStatus.Denied,await feedback.RecordAsync(tenant,id,"person@example.net",RecipientBounceKind.Hard,Ct));
            Assert.Equal(BounceRecordStatus.Denied,await feedback.RecordAsync(tenant,id,"absent@example.net",RecipientBounceKind.Hard,Ct));
            Assert.Equal(BounceRecordStatus.Recorded,await feedback.RecordAsync(tenant,id,"Person@EXAMPLE.NET",RecipientBounceKind.Temporary,Ct));
            Assert.Equal(BounceRecordStatus.Unchanged,await feedback.RecordAsync(tenant,id,"Person@example.net",RecipientBounceKind.Temporary,Ct));
            Assert.Equal(BounceRecordStatus.Recorded,await feedback.RecordAsync(tenant,id,"second@example.net",RecipientBounceKind.Temporary,Ct));
            Assert.Equal(BounceRecordStatus.Recorded,await feedback.RecordAsync(tenant,id,"Person@example.net",RecipientBounceKind.Hard,Ct));
            Assert.Equal(BounceRecordStatus.Unchanged,await feedback.RecordAsync(tenant,id,"Person@example.net",RecipientBounceKind.Temporary,Ct));
            Assert.Equal(BounceRecordStatus.Unchanged,await feedback.RecordAsync(tenant,id,"Person@example.net",RecipientBounceKind.Hard,Ct));
            var suppression=Assert.Single((await new PostgresRecipientSuppressionStore(database).ListAsync(Actor,null,100,Ct)).Entries!);
            Assert.Equal("person@example.net",suppression.Address);
            Assert.Null(suppression.ActorId);
            Assert.False(suppression.CanRelease);
            await using(var invalid=source.CreateCommand($"UPDATE email_recipient_suppressions SET release_allowed=true WHERE tenant_id='{tenant}' AND address='person@example.net'"))
            {
                var error=await Assert.ThrowsAsync<PostgresException>(()=>invalid.ExecuteNonQueryAsync(Ct));
                Assert.Equal(PostgresErrorCodes.CheckViolation,error.SqlState);
                Assert.Equal("suppression_hard_not_releasable",error.ConstraintName);
            }
            // Recreate the legacy v36 inconsistent metadata in this isolated owner schema,
            // then run the actual migration entry point. Preserve the existing revision.
            await using(var revisionCommand=source.CreateCommand($"SELECT revision FROM email_recipient_suppressions WHERE tenant_id='{tenant}' AND address='person@example.net'"))
            {
                var revision=(Guid)(await revisionCommand.ExecuteScalarAsync(Ct))!;
                await Execute($"""
                    ALTER TABLE email_recipient_suppressions DROP CONSTRAINT suppression_hard_not_releasable;
                    UPDATE email_recipient_suppressions SET release_allowed=true WHERE tenant_id='{tenant}' AND address='person@example.net';
                    DELETE FROM rystem_schema_migrations WHERE version>=37;
                    """);
                await new PostgresAdministratorStore(source).MigrateAsync(Ct);
                await using var repaired=source.CreateCommand($"SELECT NOT release_allowed AND revision='{revision}' FROM email_recipient_suppressions WHERE tenant_id='{tenant}' AND address='person@example.net'");
                Assert.Equal(true,await repaired.ExecuteScalarAsync(Ct));
            }
            Assert.Equal((6,(Guid?)null),await Enqueue("blocked",["PERSON@example.net"]));
            Assert.Equal(1,(await Enqueue("allowed",["second@example.net"])).Status);
            await using (var command=source.CreateCommand($"SELECT temporary_bounces,hard_bounces FROM rystem_api_key_outbox_status('{tenant}','{key.Id}','{id}')"))
            await using (var reader=await command.ExecuteReaderAsync(Ct))
            {
                Assert.True(await reader.ReadAsync(Ct));
                Assert.Equal(1,reader.GetInt32(0));
                Assert.Equal(1,reader.GetInt32(1));
            }
            await Execute($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) SELECT '{tenant}', 'cap'||i||'@example.net','{admin}' FROM generate_series(1,9999) i");
            Assert.Equal(BounceRecordStatus.RecordedWithTenantHold,await feedback.RecordAsync(tenant,id,"overflow@example.net",RecipientBounceKind.Hard,Ct));
            Assert.Equal((5,(Guid?)null),await Enqueue("held",["safe@example.net"]));
            await using (var command=source.CreateCommand($"SELECT count(*) FROM email_bounce_holds WHERE tenant_id='{tenant}'"))
                Assert.Equal(1L,(long)(await command.ExecuteScalarAsync(Ct))!);
            await using (var db=new NpgsqlConnection(bounceConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied=new NpgsqlCommand("SELECT * FROM email_recipient_bounces",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT ON email_recipient_bounces TO {bounceRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>bounceStore.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {bounceRole}; DROP ROLE {bounceRole}"); }
    }

    [Fact]
    public async Task Retention_purges_only_terminal_payload_and_preserves_idempotency_until_delete()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Retention",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        async Task<(int Status,Guid? Id)> Enqueue(string idempotency,string? body="Body",string? html=null)
        {
            var submission=EmailSubmission.TryCreate(sender,"a@mail.test",["b@example.net"],"Subject",body,html,idempotency)!;
            await using var cmd=source.CreateCommand("""
                SELECT * FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                    0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,@idempotency,@fingerprint,
                    ARRAY['b@example.net'],'Subject',@body,@html,@fingerprint_version,NULL,NULL,NULL)
                """);
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",key.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("idempotency",idempotency);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            cmd.Parameters.AddWithValue("body",NpgsqlDbType.Text,(object?)body??DBNull.Value);
            cmd.Parameters.AddWithValue("html",NpgsqlDbType.Text,(object?)html??DBNull.Value);
            cmd.Parameters.AddWithValue("fingerprint_version",submission.FingerprintVersionNumber);
            await using var reader=await cmd.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            return (reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetGuid(1));
        }
        var scrub=await Enqueue("scrub",body:null,html:"<p>Private HTML</p>");
        var remove=await Enqueue("remove");
        var recent=await Enqueue("recent");
        var pending=await Enqueue("pending");
        Assert.All(new[] {scrub,remove,recent,pending},x=>Assert.Equal(1,x.Status));
        await Execute($"""
            UPDATE email_outbox SET state='sent',attempt_count=1,created_at=clock_timestamp()-interval '100 days',
                completed_at=clock_timestamp()-interval '31 days' WHERE id='{scrub.Id}';
            UPDATE email_outbox SET state='uncertain',attempt_count=1,failure_code='handoff_unknown',
                created_at=clock_timestamp()-interval '100 days',completed_at=clock_timestamp()-interval '91 days' WHERE id='{remove.Id}';
            UPDATE email_outbox SET state='failed',attempt_count=1,failure_code='permanent_failure',
                completed_at=clock_timestamp()-interval '1 day' WHERE id='{recent.Id}';
            UPDATE email_outbox SET created_at=clock_timestamp()-interval '100 days' WHERE id='{pending.Id}';
            INSERT INTO email_recipient_bounces(tenant_id,message_id,recipient_index,kind)
                VALUES ('{tenant}','{scrub.Id}',1,1),('{tenant}','{remove.Id}',1,2);
            """);
        var retentionRole="retention_"+Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE ROLE {retentionRole} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {retentionRole};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_retention() TO {retentionRole};
            """);
        try
        {
            var retentionConnection=new NpgsqlConnectionStringBuilder(connection)
                {SearchPath=schema,Username=retentionRole,Password=password}.ConnectionString;
            await using var first=new PostgresOutboxRetentionStore(retentionConnection);
            await using var second=new PostgresOutboxRetentionStore(retentionConnection);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.RunBatchAsync(Ct));
            await first.ValidateAsync(source,database,Ct);
            await second.ValidateAsync(source,database,Ct);
            var race=await Task.WhenAll(first.RunBatchAsync(Ct),second.RunBatchAsync(Ct));
            Assert.Equal(1,race.Sum(x=>x.Purged));
            Assert.Equal(1,race.Sum(x=>x.Deleted));
            Assert.Equal(new OutboxRetentionResult(0,0),await first.RunBatchAsync(Ct));
            await using (var command=source.CreateCommand($"SELECT count(*) FROM email_outbox WHERE id='{scrub.Id}' AND recipients IS NULL AND subject IS NULL AND text_body IS NULL AND html_body IS NULL AND payload_purged_at IS NOT NULL"))
                Assert.Equal(1L,(long)(await command.ExecuteScalarAsync(Ct))!);
            await using (var command=source.CreateCommand($"SELECT count(*) FROM email_outbox WHERE id IN ('{recent.Id}','{pending.Id}') AND text_body='Body'"))
                Assert.Equal(2L,(long)(await command.ExecuteScalarAsync(Ct))!);
            await using (var command=source.CreateCommand($"SELECT count(*) FROM email_recipient_bounces WHERE message_id IN ('{scrub.Id}','{remove.Id}')"))
                Assert.Equal(1L,(long)(await command.ExecuteScalarAsync(Ct))!);
            await using (var command=source.CreateCommand($"SELECT temporary_bounces FROM rystem_api_key_outbox_status('{tenant}','{key.Id}','{scrub.Id}')"))
                Assert.Equal(1,(int)(await command.ExecuteScalarAsync(Ct))!);
            await using (var command=source.CreateCommand($"SELECT rystem_api_key_bounce_record('{tenant}','{scrub.Id}','b@example.net',2)"))
                Assert.Equal(0,(int)(await command.ExecuteScalarAsync(Ct))!);
            Assert.Equal((2,scrub.Id),await Enqueue("scrub",body:null,html:"<p>Private HTML</p>"));
            Assert.Equal((3,(Guid?)null),await Enqueue("scrub",body:null,html:"<p>Different HTML</p>"));
            await using (var command=source.CreateCommand($"SELECT attempts FROM email_send_key_budget WHERE key_id='{key.Id}'"))
                Assert.Equal(4,(int)(await command.ExecuteScalarAsync(Ct))!);
            var reused=await Enqueue("remove");
            Assert.Equal(1,reused.Status);
            Assert.NotEqual(remove.Id,reused.Id);
            await using (var db=new NpgsqlConnection(retentionConnection))
            {
                await db.OpenAsync(Ct);
                await using var denied=new NpgsqlCommand("SELECT text_body FROM email_outbox",db);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                    (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
            }
            await Execute($"GRANT SELECT ON email_outbox TO {retentionRole}");
            await Assert.ThrowsAsync<InvalidOperationException>(()=>first.ValidateAsync(source,database,Ct));
        }
        finally { await Execute($"DROP OWNED BY {retentionRole}; DROP ROLE {retentionRole}"); }
    }

    [Fact]
    public async Task Suppression_release_is_versioned_audited_and_cannot_remove_hard_bounce_or_hold()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Release",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var submission=EmailSubmission.TryCreate(sender,"a@mail.test",["hard@example.net"],"Subject","Body","hard")!;
        Guid message;
        await using (var cmd=source.CreateCommand("""
            SELECT message_id FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,'hard',@fingerprint,
                ARRAY['hard@example.net'],'Subject','Body',NULL::text,1,NULL,NULL,NULL)
            """))
        {
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",key.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            message=(Guid)(await cmd.ExecuteScalarAsync(Ct))!;
        }
        await Execute($"""
            GRANT EXECUTE ON FUNCTION rystem_api_key_suppression_add(uuid,uuid,bigint,text),
                rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer),
                rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text) TO {role};
            UPDATE email_outbox SET state='sent',attempt_count=1,completed_at=clock_timestamp() WHERE id='{message}';
            UPDATE email_outbox_recipients SET state='accepted' WHERE message_id='{message}';
            INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id,release_allowed)
                VALUES ('{tenant}','legacy@example.net','{admin}',false);
            """);
        var suppressions=new PostgresRecipientSuppressionStore(database);
        Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(Actor,"manual@example.net",Ct));
        Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(Actor,"hard@example.net",Ct));
        var entries=(await suppressions.ListAsync(Actor,null,100,Ct)).Entries!;
        var manual=Assert.Single(entries,x=>x.Address=="manual@example.net");
        var hard=Assert.Single(entries,x=>x.Address=="hard@example.net");
        var legacy=Assert.Single(entries,x=>x.Address=="legacy@example.net");
        Assert.True(manual.CanRelease);
        Assert.False(legacy.CanRelease);
        Assert.Equal(DomainStatus.Conflict,await suppressions.ReleaseAsync(Actor,legacy.Address,legacy.Revision,"confirmed_error",Ct));
        Assert.Equal(DomainStatus.Forbidden,await suppressions.ReleaseAsync(Actor with {Version=1},manual.Address,manual.Revision,"confirmed_error",Ct));
        Assert.Equal(DomainStatus.Conflict,await suppressions.ReleaseAsync(new(foreignTenant,otherAdmin,0),manual.Address,manual.Revision,"confirmed_error",Ct));
        await using (var cmd=source.CreateCommand($"SELECT rystem_api_key_bounce_record('{tenant}','{message}','hard@example.net',2)"))
            Assert.Equal(1,(int)(await cmd.ExecuteScalarAsync(Ct))!);
        var upgraded=Assert.Single((await suppressions.ListAsync(Actor,null,100,Ct)).Entries!,x=>x.Address==hard.Address);
        Assert.True(upgraded.IsHardBounce);
        Assert.False(upgraded.CanRelease);
        Assert.Equal(hard.ActorId,upgraded.ActorId);
        Assert.NotEqual(hard.Revision,upgraded.Revision);
        Assert.Equal(DomainStatus.Conflict,await suppressions.ReleaseAsync(Actor,hard.Address,upgraded.Revision,"confirmed_error",Ct));
        await Execute($"INSERT INTO email_bounce_holds(tenant_id) VALUES ('{tenant}')");
        var race=await Task.WhenAll(
            suppressions.ReleaseAsync(Actor,manual.Address,manual.Revision,"confirmed_error",Ct),
            suppressions.ReleaseAsync(Actor,manual.Address,manual.Revision,"confirmed_error",Ct));
        Assert.Single(race,x=>x==DomainStatus.Success);
        Assert.Single(race,x=>x==DomainStatus.Conflict);
        await using (var cmd=source.CreateCommand($"SELECT count(*) FROM email_suppression_release_audit WHERE tenant_id='{tenant}' AND revision='{manual.Revision}' AND released_by='{admin}' AND reason='confirmed_error'"))
            Assert.Equal(1L,(long)(await cmd.ExecuteScalarAsync(Ct))!);
        await using (var cmd=source.CreateCommand($"SELECT count(*) FROM email_bounce_holds WHERE tenant_id='{tenant}'"))
            Assert.Equal(1L,(long)(await cmd.ExecuteScalarAsync(Ct))!);
        Assert.Equal(DomainStatus.Success,await suppressions.AddAsync(Actor,manual.Address,Ct));
        Assert.Equal(DomainStatus.Conflict,await suppressions.ReleaseAsync(Actor,manual.Address,manual.Revision,"confirmed_error",Ct));
        await using var scope=await database.OpenAsync(tenant,Ct);
        await using var denied=new NpgsqlCommand("SELECT * FROM email_suppression_release_audit",scope.Connection,scope.Transaction);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
            (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
    }

    [Fact]
    public async Task Overflow_evidence_survives_payload_purge_and_hold_requires_complete_reconciliation()
    {
        var policy=new DomainAdmissionPolicy(allowTestDomains:true);
        var keys=new PostgresApiKeyStore(database,policy);
        var sender=(await store.CreateAsync(Actor,domain,"a@mail.test",Ct)).Sender!.Identity.Id;
        var key=(await keys.IssueAsync(Actor,"Overflow",30,[new("email.send",GrantTarget.Sender,sender)],Ct)).Key!;
        var submission=EmailSubmission.TryCreate(sender,"a@mail.test",["overflow@example.net"],"Subject","Body","overflow")!;
        Guid message;
        await using (var cmd=source.CreateCommand("""
            SELECT message_id FROM rystem_api_key_outbox_enqueue(@tenant,@key,@sender,@domain,'a@mail.test','mail.test',
                0::bigint,0::bigint,0::bigint,NULL::uuid,NULL::bigint,'overflow',@fingerprint,
                ARRAY['overflow@example.net'],'Subject','Body',NULL::text,1,NULL,NULL,NULL)
            """))
        {
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("key",key.Id);
            cmd.Parameters.AddWithValue("sender",sender);
            cmd.Parameters.AddWithValue("domain",domain);
            cmd.Parameters.AddWithValue("fingerprint",submission.CopyFingerprint());
            message=(Guid)(await cmd.ExecuteScalarAsync(Ct))!;
        }
        await Execute($"""
            GRANT EXECUTE ON FUNCTION rystem_api_key_suppression_add(uuid,uuid,bigint,text),
                rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer),
                rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text),
                rystem_api_key_bounce_hold_status(uuid,uuid,bigint),
                rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid) TO {role};
            UPDATE email_outbox SET state='sent',attempt_count=1,completed_at=clock_timestamp()-interval '31 days' WHERE id='{message}';
            UPDATE email_outbox_recipients SET state='accepted' WHERE message_id='{message}';
            INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id)
                SELECT '{tenant}','cap'||i||'@example.net','{admin}' FROM generate_series(1,10000) i;
            """);
        await using (var cmd=source.CreateCommand($"SELECT rystem_api_key_bounce_record('{tenant}','{message}','overflow@example.net',2)"))
            Assert.Equal(3,(int)(await cmd.ExecuteScalarAsync(Ct))!);
        var suppressions=new PostgresRecipientSuppressionStore(database);
        var hold=(await suppressions.ReadHoldAsync(Actor,Ct)).Hold!;
        Assert.True(hold.EvidenceComplete);
        Assert.Equal(1,hold.Remaining);
        Assert.Null((await suppressions.ReadHoldAsync(new(foreignTenant,otherAdmin,0),Ct)).Hold);
        Assert.Equal(DomainStatus.Conflict,(await suppressions.ReconcileHoldAsync(new(foreignTenant,otherAdmin,0),hold.Revision,Ct)).Status);
        Assert.Equal(DomainStatus.Forbidden,(await suppressions.ReconcileHoldAsync(Actor with {Version=1},hold.Revision,Ct)).Status);
        var blocked=await suppressions.ReconcileHoldAsync(Actor,hold.Revision,Ct);
        Assert.Equal(new BounceHoldReconciliation(DomainStatus.Success,false,0,1),blocked);
        await using (var cmd=source.CreateCommand("SELECT * FROM rystem_api_key_outbox_retention()"))
            await cmd.ExecuteNonQueryAsync(Ct);
        var manual=Assert.Single((await suppressions.ListAsync(Actor,null,1,Ct)).Entries!);
        Assert.Equal(DomainStatus.Success,await suppressions.ReleaseAsync(Actor,manual.Address,manual.Revision,"confirmed_error",Ct));
        var race=await Task.WhenAll(suppressions.ReconcileHoldAsync(Actor,hold.Revision,Ct),
            suppressions.ReconcileHoldAsync(Actor,hold.Revision,Ct));
        var released=Assert.Single(race,x=>x.Released);
        Assert.Equal(1,released.Moved);
        Assert.Equal(0,released.Remaining);
        Assert.Single(race,x=>x.Status==DomainStatus.Conflict);
        Assert.Null((await suppressions.ReadHoldAsync(Actor,Ct)).Hold);
        await using (var cmd=source.CreateCommand($"SELECT count(*) FROM email_recipient_suppressions WHERE tenant_id='{tenant}' AND address='overflow@example.net' AND source_message_id='{message}' AND NOT release_allowed"))
            Assert.Equal(1L,(long)(await cmd.ExecuteScalarAsync(Ct))!);
        await using (var cmd=source.CreateCommand($"SELECT count(*) FROM email_bounce_hold_audit WHERE tenant_id='{tenant}' AND revision='{hold.Revision}' AND released_by='{admin}'"))
            Assert.Equal(1L,(long)(await cmd.ExecuteScalarAsync(Ct))!);
        await Execute($"INSERT INTO email_bounce_holds(tenant_id,evidence_complete) VALUES ('{tenant}',false)");
        var legacy=(await suppressions.ReadHoldAsync(Actor,Ct)).Hold!;
        Assert.NotEqual(hold.Revision,legacy.Revision);
        Assert.False((await suppressions.ReconcileHoldAsync(Actor,legacy.Revision,Ct)).Released);
        Assert.NotNull((await suppressions.ReadHoldAsync(Actor,Ct)).Hold);
        await using var scope=await database.OpenAsync(tenant,Ct);
        await using var denied=new NpgsqlCommand("SELECT * FROM email_bounce_overflow",scope.Connection,scope.Transaction);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
            (await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync(Ct))).SqlState);
    }

    private async Task Execute(string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
