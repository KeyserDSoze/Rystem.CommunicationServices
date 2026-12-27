using System.Net;
using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Submission against PostgreSQL and the content store: who may send, what is kept, the limits, the check
/// at the handoff and the restricted role.</summary>
[Collection("DKIM signing")]
public sealed class SubmissionTests : PostgresHostFixture
{
    private const string Marker = "confidential-body-marker";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<SubmissionLab> LabAsync() => SubmissionLab.CreateAsync(ScopedConnection, schema);

    private static Task<string> OutboxAsync(SubmissionLab lab, string columns) =>
        lab.Mail.ScalarAsync<string>($"SELECT concat_ws('|',{columns}) FROM email_outbox");

    private static Task<long> CountAsync(SubmissionLab lab, string from) =>
        lab.Mail.ScalarAsync<long>("SELECT count(*) FROM " + from);

    [Fact]
    public async Task A_message_is_queued_by_reference_with_the_mailbox_as_its_origin()
    {
        await using var lab = await LabAsync();
        var message = SubmissionLab.Message("Cc: second@example.org\r\nBcc: third@example.org\r\n", Marker + "\r\n");

        var id = await lab.EnqueueAsync(message, "third@example.org", "second@example.org", "first@example.org");

        Assert.Equal($"mailbox|pending|{lab.Principal}|{lab.Mailbox}|4|1|1", await OutboxAsync(lab,
            "origin,state,principal_id,mailbox_id,fingerprint_version,to_count,cc_count"));
        Assert.Equal("{first@example.org,second@example.org,third@example.org}", await OutboxAsync(lab, "recipients::text"));
        // Neither the key of an API nor any part of the message.
        Assert.Equal("", await OutboxAsync(lab, "key_id,subject,text_body,html_body,group_id,from_display_name"));
        Assert.DoesNotContain(Marker, await lab.Mail.ScalarAsync<string>("SELECT string_agg(e::text,'') FROM email_outbox e"),
            StringComparison.Ordinal);
        Assert.Equal(1L, await CountAsync(lab, "email_outbox_deliveries WHERE kind=1 AND state='pending'"));
        Assert.Equal(3L, await CountAsync(lab, "email_outbox_recipients WHERE state='pending'"));
        Assert.Equal(1L, await CountAsync(lab, $"""
            email_outbox e JOIN mail_content c ON c.tenant_id=e.tenant_id AND c.id=e.content_id
            WHERE e.id='{id}' AND c.stored AND c.refs=1 AND c.unreferenced_at IS NULL
                AND encode(e.fingerprint,'hex')=c.sha256
            """));
        var files = Directory.GetFiles(lab.Mail.Folder, "*", SearchOption.AllDirectories);
        Assert.Single(files);
        Assert.DoesNotContain(Marker, Encoding.Latin1.GetString(await File.ReadAllBytesAsync(files[0])), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("owner", true)]
    [InlineData("send-as", true)]
    [InlineData("write-only", false)]
    [InlineData("not-mine", false)]
    [InlineData("alias", false)]
    [InlineData("no-identity", false)]
    [InlineData("disabled-identity", false)]
    [InlineData("unverified-domain", false)]
    [InlineData("disabled-domain", false)]
    [InlineData("no-dkim", false)]
    [InlineData("disabled-user", false)]
    [InlineData("disabled-mailbox", false)]
    [InlineData("disabled-organization", false)]
    [InlineData("other-organization", false)]
    public async Task Only_an_address_the_user_may_send_as_with_a_ready_identity_is_accepted(string situation, bool allowed)
    {
        await using var lab = await LabAsync();
        var from = SubmissionLab.Address;
        async Task SharedAsync(int? rights, bool identity = true)
        {
            from = "team@mail.test";
            var shared = await lab.Mail.MailboxAsync(lab.Tenant, lab.Domain, from);
            if (rights is { } granted) await lab.Mail.GrantAsync(lab.Tenant, shared, lab.Principal, granted);
            if (identity) await IdentityAsync(from);
        }
        Task IdentityAsync(string address) => lab.Mail.ExecuteAsync(
            $"INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{lab.Tenant}','{Guid.NewGuid()}','{lab.Domain}','{address}')");
        var identity = lab.Principal;
        var tenant = lab.Tenant;
        switch (situation)
        {
            case "send-as": await SharedAsync(5); break;
            case "write-only": await SharedAsync(3); break;
            case "not-mine": await SharedAsync(null); break;
            case "no-identity": await SharedAsync(7, identity: false); break;
            case "alias":
                from = "alias@mail.test";
                var alias = Guid.NewGuid();
                await lab.Mail.ExecuteAsync($"""
                    INSERT INTO mail_aliases(tenant_id,id) VALUES ('{lab.Tenant}','{alias}');
                    INSERT INTO mail_alias_targets(tenant_id,alias_id,mailbox_id) VALUES ('{lab.Tenant}','{alias}','{lab.Mailbox}');
                    INSERT INTO mail_addresses(address,tenant_id,domain_id,alias_id) VALUES ('{from}','{lab.Tenant}','{lab.Domain}','{alias}');
                    """);
                await IdentityAsync(from);
                break;
            case "disabled-identity": await lab.Mail.ExecuteAsync("UPDATE email_senders SET enabled=false"); break;
            case "unverified-domain": await lab.Mail.ExecuteAsync("UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 minute'"); break;
            case "disabled-domain": await lab.Mail.ExecuteAsync("UPDATE email_domains SET enabled=false,verified_until=NULL"); break;
            case "no-dkim": await lab.Mail.ExecuteAsync("UPDATE email_dkim_keys SET publication_verified_until=clock_timestamp()-interval '1 minute'"); break;
            case "disabled-user": await lab.Mail.ExecuteAsync("UPDATE mail_principals SET enabled=false"); break;
            case "disabled-mailbox": await lab.Mail.ExecuteAsync("UPDATE mail_mailboxes SET enabled=false"); break;
            case "disabled-organization": await lab.Mail.ExecuteAsync("UPDATE tenants SET active=false"); break;
            case "other-organization":
                tenant = await lab.Mail.TenantAsync("Other");
                identity = await lab.Mail.PrincipalAsync(tenant, "eve");
                break;
        }
        var expected = allowed ? SubmissionStatus.Accepted : SubmissionStatus.NotAuthorized;
        var caller = lab.Identity with { TenantId = tenant, PrincipalId = identity };

        // Asked at MAIL, and decided again when the message is queued.
        Assert.Equal(expected, await lab.Service().CheckAsync(caller, from, [], Ct));
        var outcome = await lab.Service().SubmitAsync(caller, from, ["first@example.org"], SubmissionLab.Message(from: from), Ct);
        Assert.Equal(expected, outcome.Status);
        Assert.Equal(allowed ? 1L : 0L, await CountAsync(lab, "email_outbox"));
        if (!allowed) Assert.Empty(Directory.GetFiles(lab.Mail.Folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task The_header_must_name_the_envelope_sender_and_be_readable()
    {
        await using var lab = await LabAsync();
        async Task<SubmissionStatus> Status(byte[] message) => (await lab.SubmitAsync(message)).Status;

        Assert.Equal(SubmissionStatus.Author, await Status(SubmissionLab.Message(from: "ceo@mail.test")));
        Assert.Equal(SubmissionStatus.Author, await Status(SubmissionLab.Message("From: ceo@bank.test\r\n")));
        Assert.Equal(SubmissionStatus.Malformed, await Status(SubmissionLab.Message("Subject: again\r\n")));
        Assert.Equal(SubmissionStatus.NotAscii, await Status(SubmissionLab.Message("X-Name: \u00e8\r\n")));
        Assert.Equal(SubmissionStatus.HeaderTooLarge, await Status(SubmissionLab.Message(
            string.Concat(Enumerable.Repeat("X-Many: y\r\n", 100)))));
        Assert.Equal(SubmissionStatus.TooLarge, await Status(SubmissionLab.Message(body:
            new string('a', 100) + "\r\n" + string.Concat(Enumerable.Repeat(new string('a', 998) + "\r\n", 10_500)))));
        Assert.Equal(0L, await CountAsync(lab, "mail_content"));
    }

    [Fact]
    public async Task A_suppressed_recipient_and_a_sending_hold_stop_the_message_before_it_is_accepted()
    {
        await using var lab = await LabAsync();
        await lab.Mail.ExecuteAsync(
            $"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.Tenant}','gone@example.org','{lab.Delivery.AdminId}')");

        Assert.Equal(SubmissionStatus.Suppressed,
            await lab.Service().CheckAsync(lab.Identity, SubmissionLab.Address, ["Gone@example.org"], Ct));
        Assert.Equal(SubmissionStatus.Suppressed,
            (await lab.SubmitAsync(null, "first@example.org", "gone@example.org")).Status);
        await lab.Mail.ExecuteAsync($"INSERT INTO email_bounce_holds(tenant_id) VALUES ('{lab.Tenant}')");
        Assert.Equal(SubmissionStatus.OnHold, (await lab.SubmitAsync()).Status);
        Assert.Equal(0L, await CountAsync(lab, "email_outbox"));
    }

    [Fact]
    public async Task Without_an_allowed_transport_or_a_ready_direct_domain_nothing_is_queued()
    {
        await using var lab = await SubmissionLab.CreateAsync(ScopedConnection, schema, null);
        Assert.Equal(SubmissionStatus.TransportUnavailable, (await lab.SubmitAsync()).Status);

        await lab.Mail.ExecuteAsync($"""
            UPDATE email_direct_settings SET enabled=true, bounce_host='mx.platform.test', spf_include='spf.platform.test';
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                VALUES ('{lab.Tenant}',true,true,true,1);
            """);
        await lab.Delivery.SelectAsync(TransportKind.Direct);
        Assert.Equal(SubmissionStatus.DomainNotReady, (await lab.SubmitAsync()).Status);
    }

    [Fact]
    public async Task A_user_sends_thirty_messages_a_minute_and_a_thousand_recipients_a_day()
    {
        await using var lab = await LabAsync();
        for (var i = 0; i < 30; i++) await lab.EnqueueAsync();
        Assert.Equal(SubmissionStatus.PrincipalLimit,
            await lab.Service().CheckAsync(lab.Identity, SubmissionLab.Address, [], Ct));
        Assert.Equal(SubmissionStatus.PrincipalLimit, (await lab.SubmitAsync()).Status);

        // An hour later the minute is free again, but the day fills up: 49 messages of 20 recipients, then one of 19.
        await lab.Mail.ExecuteAsync("UPDATE email_outbox SET created_at=clock_timestamp()-interval '1 hour'");
        for (var i = 0; i < 19; i++) await lab.EnqueueAsync();
        await lab.Mail.ExecuteAsync("""
            UPDATE email_outbox SET created_at=clock_timestamp()-interval '1 hour',
                recipients=ARRAY(SELECT 'r'||g||'@example.org' FROM generate_series(1,20) g)
            """);
        await lab.EnqueueAsync(null, Enumerable.Range(0, 19).Select(x => $"x{x}@example.org").ToArray());
        Assert.Equal(SubmissionStatus.PrincipalLimit,
            await lab.Service().CheckAsync(lab.Identity, SubmissionLab.Address, ["a@example.org", "b@example.org"], Ct));
        Assert.Equal(SubmissionStatus.PrincipalLimit, (await lab.SubmitAsync(null, "a@example.org", "b@example.org")).Status);
        await lab.EnqueueAsync(null, "a@example.org");
        Assert.Equal(SubmissionStatus.PrincipalLimit,
            await lab.Service().CheckAsync(lab.Identity, SubmissionLab.Address, [], Ct));
    }

    [Fact]
    public async Task The_organization_minute_budget_is_shared_with_the_api()
    {
        await using var lab = await LabAsync();
        await lab.EnqueueAsync();
        Assert.Equal(1L, await CountAsync(lab, "email_send_tenant_budget WHERE attempts=1"));
        await lab.Mail.ExecuteAsync("UPDATE email_send_tenant_budget SET attempts=200");
        Assert.Equal(SubmissionStatus.OrganizationBusy, (await lab.SubmitAsync()).Status);
        Assert.Equal(1L, await CountAsync(lab, "email_outbox"));
    }

    [Fact]
    public async Task A_required_malware_scan_decides_before_anything_is_stored()
    {
        await using var lab = await LabAsync();
        await lab.Mail.ExecuteAsync("UPDATE mail_settings SET malware_scan=1");

        lab.Scanner.Outcome = ContentScanOutcome.Infected;
        Assert.Equal(SubmissionStatus.Infected, (await lab.SubmitAsync()).Status);
        lab.Scanner.Outcome = ContentScanOutcome.Unavailable;
        Assert.Equal(SubmissionStatus.ScanUnavailable, (await lab.SubmitAsync()).Status);
        var noScanner = new SubmissionService(lab.Store, lab.Mail.Content, null, new Infrastructures.Email.SubmittedMimeReader(),
            TimeProvider.System);
        Assert.Equal(SubmissionStatus.ScanUnavailable, (await noScanner.SubmitAsync(lab.Identity, SubmissionLab.Address,
            ["first@example.org"], SubmissionLab.Message(), Ct)).Status);
        Assert.Equal(0L, await CountAsync(lab, "mail_content"));

        lab.Scanner.Outcome = ContentScanOutcome.Clean;
        await lab.EnqueueAsync();
        Assert.Equal(3, lab.Scanner.Scans);
        // The organization may turn the requirement off.
        await lab.Mail.ExecuteAsync("UPDATE mail_settings SET malware_scan=0");
        await lab.EnqueueAsync();
        Assert.Equal(3, lab.Scanner.Scans);
    }

    [Fact]
    public async Task Unavailable_storage_refuses_temporarily_and_queues_nothing()
    {
        await using var lab = await LabAsync();
        var outcome = await lab.Service(content: new BrokenStore()).SubmitAsync(lab.Identity, SubmissionLab.Address,
            ["first@example.org"], SubmissionLab.Message(), Ct);
        Assert.Equal(SubmissionStatus.Unavailable, outcome.Status);
        Assert.Equal(0L, await CountAsync(lab, "email_outbox"));
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("grant-removed")]
    [InlineData("user-disabled")]
    [InlineData("identity-disabled")]
    [InlineData("identity-changed")]
    [InlineData("mailbox-disabled")]
    [InlineData("address-removed")]
    public async Task What_allowed_the_message_is_checked_again_at_the_handoff(string change)
    {
        await using var lab = await LabAsync();
        const string from = "team@mail.test";
        var shared = await lab.Mail.MailboxAsync(lab.Tenant, lab.Domain, from);
        await lab.Mail.GrantAsync(lab.Tenant, shared, lab.Principal, 5);
        await lab.Mail.ExecuteAsync(
            $"INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{lab.Tenant}','{Guid.NewGuid()}','{lab.Domain}','{from}')");
        var outcome = await lab.SubmitAsAsync(from);
        Assert.Equal(SubmissionStatus.Accepted, outcome.Status);
        var transport = new ScriptedTransport
        {
            // Withdrawn after routing and signing, just before the fence.
            BeforeFence = () => change switch
            {
                "grant-removed" => lab.Mail.ExecuteAsync("DELETE FROM mail_grants"),
                "user-disabled" => lab.Mail.ExecuteAsync("UPDATE mail_principals SET enabled=false"),
                "identity-disabled" => lab.Mail.ExecuteAsync($"UPDATE email_senders SET enabled=false WHERE address='{from}'"),
                "identity-changed" => lab.Mail.ExecuteAsync($"UPDATE email_senders SET version=version+1 WHERE address='{from}'"),
                "mailbox-disabled" => lab.Mail.ExecuteAsync($"UPDATE mail_mailboxes SET enabled=false WHERE id='{shared}'"),
                "address-removed" => lab.Mail.ExecuteAsync($"UPDATE mail_addresses SET mailbox_id=NULL,released_at=clock_timestamp() WHERE address='{from}'"),
                _ => Task.CompletedTask
            }
        };

        await lab.Dispatcher(transport).RunOnceAsync(Ct);

        var accepted = change == "accepted";
        Assert.Equal(accepted ? 1 : 0, transport.Grants.Count);
        Assert.Equal(accepted ? "sent|" : "failed|authorization_denied", await lab.Mail.ScalarAsync<string>(
            "SELECT state||'|'||COALESCE(failure_code,'') FROM email_outbox"));
        // Finished one way or the other, the content is no longer held.
        Assert.Equal(1L, await CountAsync(lab, "email_outbox WHERE content_id IS NULL"));
        Assert.Equal(1L, await CountAsync(lab, "mail_content WHERE refs=0 AND unreferenced_at IS NOT NULL"));
    }

    [Fact]
    public async Task A_dispatcher_that_cannot_read_the_content_waits_and_says_why()
    {
        await using var lab = await LabAsync();
        var id = await lab.EnqueueAsync();
        var transport = new ScriptedTransport();

        await lab.Dispatcher(transport, configured: false).RunOnceAsync(Ct);
        Assert.Equal(("pending", 1, "content_unavailable"), await lab.Delivery.UnitAsync(id));
        await lab.Delivery.MakeDueAsync();
        await lab.Dispatcher(transport, new BrokenStore()).RunOnceAsync(Ct);
        Assert.Equal(("pending", 2, "content_unavailable"), await lab.Delivery.UnitAsync(id));
        await lab.Delivery.MakeDueAsync();
        var file = Assert.Single(Directory.GetFiles(lab.Mail.Folder, "*", SearchOption.AllDirectories));
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^1] ^= 1;
        File.SetAttributes(file, FileAttributes.Normal);
        await File.WriteAllBytesAsync(file, bytes);
        await lab.Dispatcher(transport).RunOnceAsync(Ct);

        // Still waiting: a host that reads the wrong volume or keys loses no mail.
        Assert.Equal(("pending", 3, "content_unreadable"), await lab.Delivery.UnitAsync(id));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task Retention_scrubs_and_deletes_a_submitted_message_like_any_other()
    {
        await using var lab = await LabAsync();
        await lab.EnqueueAsync();
        await lab.Dispatcher(new ScriptedTransport()).RunOnceAsync(Ct);
        await lab.Mail.ExecuteAsync("UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days'");
        await lab.Mail.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.Equal(1L, await CountAsync(lab, "email_outbox WHERE payload_purged_at IS NOT NULL AND recipients IS NULL"));
        await lab.Mail.ExecuteAsync("UPDATE email_outbox SET completed_at=clock_timestamp()-interval '91 days'");
        await lab.Mail.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.Equal(0L, await CountAsync(lab, "email_outbox"));
        Assert.Equal(1L, await CountAsync(lab, "mail_content WHERE refs=0"));
    }

    [Fact]
    public async Task The_submission_role_reads_nothing_and_cannot_send_another_stored_content()
    {
        await using var lab = await LabAsync();
        await using var submit = NpgsqlDataSource.Create(lab.SubmitRole);
        async Task<PostgresException> Refused(string sql)
        {
            await using var command = submit.CreateCommand(sql);
            return await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        }
        foreach (var table in new[] { "email_outbox", "mail_content", "mail_principals", "email_senders", "mail_app_passwords" })
            Assert.Equal("42501", (await Refused($"SELECT * FROM {table}")).SqlState);
        Assert.Equal("42501", (await Refused(
            "SELECT * FROM rystem_delivery_content(gen_random_uuid(),gen_random_uuid(),gen_random_uuid(),gen_random_uuid())")).SqlState);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateAuthAsync(submit, Ct));

        await lab.EnqueueAsync();
        var stored = await lab.Mail.ScalarAsync<Guid>("SELECT content_id FROM email_outbox");
        var reference = new StoredSubmission(stored, 10, new string('a', 64), new byte[60], SubmissionLab.Address,
            new(["first@example.org"], [], []));
        Assert.Equal(SubmissionStatus.Unavailable,
            (await lab.Store.EnqueueAsync(lab.Tenant, lab.Principal, reference, Ct)).Status);
        Assert.Equal(1L, await CountAsync(lab, "email_outbox"));
    }

    [Fact]
    public async Task The_delivery_role_reads_only_the_content_of_the_unit_it_holds()
    {
        await using var lab = await LabAsync();
        await lab.EnqueueAsync();
        var lease = await lab.Delivery.Store.ClaimAsync([TransportKind.PlatformRelay], Ct);
        Assert.NotNull(lease);
        var reader = new PostgresSubmittedContentReader(lab.Delivery.Store, lab.Mail.Content);

        var content = await reader.ReadAsync(lease.Reference, Ct);
        Assert.Contains("Hello there.", Encoding.Latin1.GetString(content.Mime!), StringComparison.Ordinal);
        foreach (var other in new[]
        {
            lease.Reference with { LeaseId = Guid.NewGuid() }, lease.Reference with { DeliveryId = Guid.NewGuid() },
            lease.Reference with { TenantId = Guid.NewGuid() }
        })
            Assert.Null((await reader.ReadAsync(other, Ct)).Mime);
    }

    [Fact]
    public async Task The_application_dispatches_a_submitted_message()
    {
        await using var lab = await LabAsync();
        await lab.EnqueueAsync();
        await using var peer = new FakeSmtpPeer();
        var worker = await lab.Delivery.RoleAsync(DeliveryLab.WorkerFunctions);
        var settings = new Dictionary<string, string?>
        {
            ["EmailOutbox:DispatchEnabled"] = "true",
            ["EmailDkim:Enabled"] = "true",
            ["EmailDkim:WrappingKeyId"] = "synthetic",
            ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(lab.Delivery.WrappingKey),
            ["EmailSmtp:Host"] = "localhost",
            ["EmailSmtp:Port"] = peer.Port.ToString(),
            ["EmailSmtp:Tls"] = "StartTls",
            ["ConnectionStrings:PostgresOutboxWorker"] = worker,
            ["ConnectionStrings:PostgresDkimSigning"] = lab.Delivery.SigningConnection,
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = lab.Mail.Folder,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(lab.Mail.Key)
        };
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services => services.AddSingleton(peer.Trust));
        });
        using var client = host.CreateClient();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        while (await lab.Mail.ScalarAsync<string>("SELECT state FROM email_outbox") is var state && state != "sent")
        {
            Assert.False(deadline.IsCancellationRequested, state);
            await Task.Delay(100);
        }
        Assert.Single(peer.Messages);
    }

    private static Task SubscribeAsync(SubmissionLab lab, string state) => lab.Mail.ExecuteAsync($"""
        INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{lab.Tenant}','{state}')
        ON CONFLICT (subscription_id) DO UPDATE SET state='{state}'
        """);

    [Theory]
    [InlineData("pending")]
    [InlineData("suspended")]
    [InlineData("unsubscribed")]
    public async Task A_subscription_that_is_not_active_stops_submission_before_the_message(string state)
    {
        await using var lab = await LabAsync();
        await SubscribeAsync(lab, state);

        Assert.Equal(SubmissionStatus.SubscriptionInactive,
            await lab.Service().CheckAsync(lab.Identity, SubmissionLab.Address, [], Ct));
        Assert.Equal(SubmissionStatus.SubscriptionInactive, (await lab.SubmitAsync()).Status);
        Assert.Equal(0L, await CountAsync(lab, "email_outbox"));
        Assert.Equal(0L, await CountAsync(lab, "marketplace_usage"));
    }

    [Fact]
    public async Task Every_recipient_of_a_submitted_message_is_counted()
    {
        await using var lab = await LabAsync();
        await SubscribeAsync(lab, "active");
        var message = SubmissionLab.Message("Cc: second@example.org\r\n");

        await lab.EnqueueAsync(message, "third@example.org", "second@example.org", "first@example.org");

        Assert.Equal(3L, await lab.Mail.ScalarAsync<long>("SELECT sum(quantity) FROM marketplace_usage"));
    }

    [Fact]
    public async Task An_archived_service_refuses_submission_as_its_addresses()
    {
        await using var lab = await LabAsync();
        // The lab's domain is in the first service, which nobody can archive: here it stops being the first.
        await lab.Mail.ExecuteAsync($"""
            UPDATE organization_services SET is_default=false, archived_at=clock_timestamp() WHERE tenant_id='{lab.Tenant}'
            """);

        var reply = (await new SubmissionMailHandler(lab.Identity, new StillSignedIn(), lab.Service(), new SemaphoreSlim(1))
            .BeginAsync(new InboundEnvelope("session", IPAddress.Loopback, "client.test", true, SubmissionLab.Address), Ct)).Reply;

        Assert.Equal((550, "5.7.1"), (reply.Code, reply.Enhanced));
        Assert.Equal(SubmissionStatus.ServiceArchived, (await lab.SubmitAsync()).Status);
        Assert.Equal(0L, await CountAsync(lab, "email_outbox"));
    }

    private sealed class StillSignedIn : IMailAuthenticator
    {
        public Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<MailAuthResult> AuthenticateTokenAsync(string user, string token, MailScopes scope, IPAddress source,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class BrokenStore : IContentStore
    {
        public Task<ContentReference> PutAsync(ContentKey key, Stream content, long maximumLength, CancellationToken ct) =>
            throw new ContentUnavailableException();
        public Task<Stream> OpenReadAsync(ContentReference reference, long offset, CancellationToken ct) =>
            throw new ContentUnavailableException();
        public Task DeleteAsync(ContentKey key, CancellationToken ct) => throw new ContentUnavailableException();
    }
}
