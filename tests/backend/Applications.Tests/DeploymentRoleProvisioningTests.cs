using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The grant files of deploy/database, applied to a schema migrated by a non-superuser owner,
/// must pass the startup guard of every capability.</summary>
public sealed class DeploymentRoleProvisioningTests
{
    private static readonly string[] Roles =
    [
        "rystem_auth", "rystem_tenant", "rystem_api_key_ingress", "rystem_api_key_auth", "rystem_api_key_send",
        "rystem_outbox_enqueue", "rystem_outbox_status", "rystem_dns_worker", "rystem_outbox_retention",
        "rystem_outbox_worker", "rystem_signing", "rystem_feedback_correlation", "rystem_bounce_feedback",
        "rystem_dns_provisioning", "rystem_delivery", "rystem_mx", "rystem_mail_access", "rystem_mail_maintenance",
        "rystem_mail_auth", "rystem_mail_submit", "rystem_mail_user", "rystem_marketplace", "rystem_webhook_dispatch",
        "rystem_email_upload", "rystem_content_retention"
    ];

    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public void There_is_one_grant_file_per_capability()
    {
        Assert.Equal(Roles.Order(StringComparer.Ordinal),
            Directory.GetFiles(GrantFolder(), "*.sql").Select(x => Path.GetFileNameWithoutExtension(x)!)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Grant_files_pass_every_capability_guard_after_a_non_superuser_migration()
    {
        var server = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TEST_POSTGRES")
            ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test");
        var database = "provision_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var owner = "owner_" + Guid.NewGuid().ToString("N");
        var inside = new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = database, Pooling = false };
        string As(string role) => new NpgsqlConnectionStringBuilder(inside.ConnectionString)
        {
            Username = role, Password = password, SearchPath = "rystem"
        }.ConnectionString;

        await Execute(server.ConnectionString, $"CREATE DATABASE {database}");
        try
        {
            await Execute(server.ConnectionString, $"CREATE ROLE {owner} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS");
            foreach (var role in Roles)
                await Execute(server.ConnectionString, $"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS");
            await Execute(inside.ConnectionString, $"CREATE SCHEMA rystem AUTHORIZATION {owner}");
            await using (var migrator = NpgsqlDataSource.Create(As(owner)))
                await new PostgresAdministratorStore(migrator).MigrateAsync(Ct);
            // Twice: provisioning is repeated after every upgrade.
            for (var pass = 0; pass < 2; pass++)
                foreach (var role in Roles)
                    await Execute(inside.ConnectionString, await File.ReadAllTextAsync(Path.Combine(GrantFolder(), role + ".sql"), Ct));

            await using var runtime = NpgsqlDataSource.Create(As("rystem_auth"));
            await using var tenant = TenantDatabase.FromDedicatedSource(NpgsqlDataSource.Create(As("rystem_tenant")));
            await RuntimeDatabaseGuard.ValidateAsync(runtime, tenant, Ct);
            await using var ingress = new PostgresApiKeyIngressStore(As("rystem_api_key_ingress"));
            await ingress.ValidateAsync(runtime, tenant, Ct);
            await using var authentication = new PostgresApiKeyAuthenticationStore(As("rystem_api_key_auth"));
            await authentication.ValidateAsync(runtime, tenant, Ct);
            await using var send = new PostgresApiKeySendAuthorizationStore(As("rystem_api_key_send"));
            await send.ValidateAsync(runtime, tenant, Ct);
            await using var enqueue = new PostgresEmailOutboxStore(As("rystem_outbox_enqueue"));
            await enqueue.ValidateAsync(runtime, tenant, Ct);
            await using var status = new PostgresOutboxStatusStore(As("rystem_outbox_status"));
            await status.ValidateAsync(runtime, tenant, Ct);
            await using var dns = new PostgresDnsRefreshStore(As("rystem_dns_worker"));
            await dns.ValidateAsync(runtime, tenant, Ct);
            await using var provisioning = new Rystem.CommunicationServices.Infrastructures.Dns.PostgresDnsOperationQueue(
                NpgsqlDataSource.Create(As("rystem_dns_provisioning")));
            await provisioning.ValidateAsync(runtime, tenant, Ct);
            await using var retention = new PostgresOutboxRetentionStore(As("rystem_outbox_retention"));
            await retention.ValidateAsync(runtime, tenant, Ct);
            // Attachments (001): staging and cleanup, neither passing for the other.
            await using var uploads = new PostgresUploadStore(As("rystem_email_upload"));
            await uploads.ValidateAsync(runtime, tenant, Ct);
            await using var content = new PostgresContentRetentionStore(As("rystem_content_retention"));
            await content.ValidateAsync(runtime, tenant, Ct);
            await using var wrong = new PostgresUploadStore(As("rystem_content_retention"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.ValidateAsync(runtime, tenant, Ct));
            await using var worker = new PostgresDeliveryStore(As("rystem_outbox_worker"));
            await worker.ValidateAsync(runtime, tenant, Ct);
            await using var signing = new PostgresDkimSigningStore(As("rystem_signing"));
            await signing.ValidateAsync(runtime, tenant, Ct);
            // A delivery host: its own role, plus the signing one.
            await using var hostKeys = NpgsqlDataSource.Create(As("rystem_signing"));
            await using var host = new PostgresDeliveryStore(As("rystem_delivery"));
            await host.ValidateHostAsync(hostKeys, Ct);
            await using var correlation = new PostgresFeedbackCorrelationStore(As("rystem_feedback_correlation"));
            await correlation.ValidateAsync(runtime, tenant, Ct);
            await using var bounce = new PostgresRecipientBounceStore(As("rystem_bounce_feedback"));
            await bounce.ValidateAsync(runtime, tenant, Ct);

            // The bounce listener.
            await using var mx = new PostgresReturnPathStore(As("rystem_mx"));
            await mx.ValidateAsync(Ct);

            // Mailboxes (008): the store and its maintenance.
            await using var access = NpgsqlDataSource.Create(As("rystem_mail_access"));
            await PostgresMailRoleGuard.ValidateAccessAsync(access, Ct);
            await using var maintenance = NpgsqlDataSource.Create(As("rystem_mail_maintenance"));
            await PostgresMailRoleGuard.ValidateMaintenanceAsync(maintenance, Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateAccessAsync(maintenance, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateMaintenanceAsync(access, Ct));

            // Signing in to a mailbox (009).
            await using var signIn = new PostgresMailCredentialStore(As("rystem_mail_auth"));
            await signIn.ValidateAsync(Ct);

            // The mail settings page of mail users (009), and no other role passes for it.
            await using var page = NpgsqlDataSource.Create(As("rystem_mail_user"));
            await PostgresMailRoleGuard.ValidateUserAsync(page, Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateAuthAsync(page, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateUserAsync(
                NpgsqlDataSource.Create(As("rystem_mail_auth")), Ct));

            // Submission (009): the role the submission host queues mail with.
            await using var submission = new PostgresSubmissionStore(As("rystem_mail_submit"));
            await submission.ValidateAsync(Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateAuthAsync(
                NpgsqlDataSource.Create(As("rystem_mail_submit")), Ct));

            // Full inbound mail (004) adds the mailbox functions to the listener, and neither mode accepts the other.
            await using var listener = NpgsqlDataSource.Create(As("rystem_mx"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMxRoleGuard.ValidateAsync(listener, true, Ct));
            await Execute(inside.ConnectionString, await File.ReadAllTextAsync(
                Path.Combine(GrantFolder(), "..", "optional", "mx_mailboxes.sql"), Ct));
            await PostgresMxRoleGuard.ValidateAsync(listener, true, Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMxRoleGuard.ValidateAsync(listener, false, Ct));
            await RuntimeDatabaseGuard.ValidateAsync(runtime, tenant, Ct);

            // The marketplace (013): functions only, and no other role passes for it.
            await using var marketplace = NpgsqlDataSource.Create(As("rystem_marketplace"));
            await PostgresMarketplaceRoleGuard.ValidateAsync(marketplace, Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMarketplaceRoleGuard.ValidateAsync(
                NpgsqlDataSource.Create(As("rystem_mail_submit")), Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresMailRoleGuard.ValidateSubmitAsync(marketplace, Ct));
            // What the sign-in and the portal views read through the existing roles.
            await using (var views = NpgsqlDataSource.Create(As("rystem_auth")))
            {
                Assert.Empty(await new PostgresEntraAccountStore(views).FindAsync(Guid.NewGuid(), Guid.NewGuid(), Ct));
                var store = new PostgresMarketplaceViewStore(tenant, views,
                    new(new Dictionary<string, string> { ["email"] = "email_sent" }));
                Assert.Null(await store.FindAsync(Guid.NewGuid(), Ct));
                Assert.False(await store.HasSubscriptionAsync(Guid.NewGuid(), Ct));
                Assert.Null(await store.OverviewAsync(new(Guid.NewGuid(), Guid.NewGuid(), 0), Ct));
            }

            // Webhooks (003): four functions for the dispatcher, the rest through the tenant role.
            await using var hooks = new PostgresWebhookDeliveryStore(As("rystem_webhook_dispatch"));
            await hooks.ValidateAsync(runtime, tenant, Ct);
            await using var impostor = new PostgresWebhookDeliveryStore(As("rystem_marketplace"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => impostor.ValidateAsync(runtime, tenant, Ct));
            Assert.Empty(await new PostgresWebhookEndpointStore(tenant).ListAsync(new(Guid.NewGuid(), Guid.NewGuid(), 0), Ct));
            var organization = Guid.NewGuid();
            await Execute(inside.ConnectionString, $"""
                SET search_path = rystem;
                INSERT INTO tenants(id,name) VALUES ('{organization}','Hooks');
                INSERT INTO email_webhook_endpoints(tenant_id,id,url,state,secret_id,secret_key_id,secret_envelope)
                    VALUES ('{organization}',gen_random_uuid(),'https://hooks.example.com/a','active',gen_random_uuid(),'k','\x01');
                SELECT rystem_mail_event_append('{organization}','email.relayed',gen_random_uuid(),0,1::smallint,1,NULL,NULL,NULL,'one');
                """);
            Assert.Equal("email.relayed", Assert.Single(await hooks.ClaimAsync(TimeSpan.FromSeconds(60), 10, Ct)).Type);
            Assert.Equal(1, await hooks.BacklogAsync(Ct));

            // With email templates enabled, one more file is applied on top (provision.sh grant).
            await Execute(inside.ConnectionString, await File.ReadAllTextAsync(
                Path.Combine(GrantFolder(), "..", "optional", "email_templates.sql"), Ct));
            await using var templated = new PostgresEmailOutboxStore(As("rystem_outbox_enqueue"), templates: true);
            await templated.ValidateAsync(runtime, tenant, Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => enqueue.ValidateAsync(runtime, tenant, Ct));
        }
        finally
        {
            await Execute(server.ConnectionString, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
            foreach (var role in Roles.Append(owner))
                await Execute(server.ConnectionString, $"DROP ROLE IF EXISTS {role}");
        }
    }

    private static string GrantFolder()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Rystem.CommunicationServices.slnx")))
                return Path.Combine(directory.FullName, "deploy", "database", "roles");
        throw new InvalidOperationException("Repository root not found.");
    }

    private static async Task Execute(string connection, string sql)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
