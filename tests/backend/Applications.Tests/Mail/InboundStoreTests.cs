using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Recipient resolution and delivery with the listener's role of deploy/database (008-FR-004, 004-FR-026).</summary>
public sealed class InboundStoreTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private sealed record World(MailLab Lab, PostgresInboundStore Store, string Role, Guid Tenant, Guid Domain,
        Guid Anna, Guid Info) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Store.DisposeAsync();
            await Lab.DisposeAsync();
        }

        public async Task<bool> DeliverAsync(string[] recipients, bool junk = false, string subject = "Ciao")
        {
            var id = Guid.NewGuid();
            Assert.Equal(ContentReservation.Reserved, await Store.ReserveAsync(Tenant, id, Ct));
            var message = MailLab.Message(subject);
            var content = await Lab.Content.PutAsync(new(Tenant, id), message, message.Length, Ct);
            message.Position = 0;
            return await Store.DeliverAsync(content, recipients, message, new(junk, "pass", "pass", "pass", true), Ct);
        }
    }

    private async Task<World> WorldAsync()
    {
        var lab = await MailLab.CreateAsync(ScopedConnection, schema);
        var tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        var anna = await lab.MailboxAsync(tenant, domain, "anna@mail.test");
        var info = await lab.MailboxAsync(tenant, domain, "info@mail.test");
        await lab.ReceiveAsync(tenant, domain, "mail.test", info);
        var sales = Guid.NewGuid();
        await lab.ExecuteAsync($"""
            INSERT INTO mail_aliases(tenant_id,id) VALUES ('{tenant}','{sales}');
            INSERT INTO mail_alias_targets(tenant_id,alias_id,mailbox_id) VALUES ('{tenant}','{sales}','{anna}'),('{tenant}','{sales}','{info}');
            INSERT INTO mail_addresses(address,tenant_id,domain_id,alias_id) VALUES ('sales@mail.test','{tenant}','{domain}','{sales}');
            """);
        var role = await lab.RoleAsync("rystem_mx", "mx_mailboxes");
        return new(lab, new PostgresInboundStore(role), role, tenant, domain, anna, info);
    }

    private static async Task<(RecipientStatus, string)> ResolveAsync(World world, string address)
    {
        var found = await world.Store.ResolveAsync(address, Ct);
        return (found.Status, Boxes(found.Mailboxes.ToArray()));
    }

    private static string Boxes(params Guid[] ids) => string.Join(',', ids.Order());

    [Fact]
    public async Task A_suspended_organization_still_receives_and_an_unsubscribed_one_no_more()
    {
        await using var world = await WorldAsync();
        await world.Lab.ExecuteAsync($"INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{world.Tenant}','suspended')");
        Assert.Equal((RecipientStatus.Accepted, Boxes(world.Anna)), await ResolveAsync(world, "anna@mail.test"));
        Assert.True(await world.DeliverAsync(["anna@mail.test"]));

        await world.Lab.ExecuteAsync("UPDATE marketplace_subscriptions SET state='unsubscribed'");

        Assert.Equal((RecipientStatus.Disabled, ""), await ResolveAsync(world, "anna@mail.test"));
        // What arrived before is kept.
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
    }

    [Fact]
    public async Task An_address_resolves_to_its_mailboxes_or_to_a_reason()
    {
        await using var world = await WorldAsync();
        var both = Boxes(world.Anna, world.Info);
        Assert.Equal((RecipientStatus.Accepted, Boxes(world.Anna)), await ResolveAsync(world, "Anna@Mail.Test"));
        Assert.Equal((RecipientStatus.Accepted, both), await ResolveAsync(world, "sales@mail.test"));
        Assert.Equal((RecipientStatus.Accepted, Boxes(world.Anna)), await ResolveAsync(world, "anna+news@mail.test"));
        Assert.Equal((RecipientStatus.Accepted, Boxes(world.Info)), await ResolveAsync(world, "postmaster@mail.test"));
        Assert.Equal((RecipientStatus.Accepted, Boxes(world.Info)), await ResolveAsync(world, "Abuse@mail.test"));
        Assert.Equal(world.Tenant, (await world.Store.ResolveAsync("anna@mail.test", Ct)).TenantId);
        Assert.Equal((RecipientStatus.Unknown, ""), await ResolveAsync(world, "nobody@mail.test"));
        Assert.Equal((RecipientStatus.Unknown, ""), await ResolveAsync(world, "\"anna\"@mail.test"));
        Assert.Equal((RecipientStatus.NotHosted, ""), await ResolveAsync(world, "anna@elsewhere.test"));

        // The catch-all takes what nothing else claims, but not an address that was deleted recently.
        await world.Lab.ExecuteAsync($"UPDATE mail_inbound_domains SET catch_all_mailbox_id='{world.Anna}'");
        Assert.Equal((RecipientStatus.Accepted, Boxes(world.Anna)), await ResolveAsync(world, "nobody@mail.test"));
        await world.Lab.ExecuteAsync("UPDATE mail_addresses SET alias_id=NULL, released_at=clock_timestamp() WHERE address='sales@mail.test'");
        Assert.Equal((RecipientStatus.Disabled, ""), await ResolveAsync(world, "sales@mail.test"));

        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET quota_messages=1, message_count=1 WHERE id='{world.Anna}'");
        Assert.Equal((RecipientStatus.OverQuota, Boxes(world.Anna)), await ResolveAsync(world, "anna@mail.test"));
        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET enabled=false WHERE id='{world.Anna}'");
        Assert.Equal((RecipientStatus.Disabled, ""), await ResolveAsync(world, "anna@mail.test"));
        await world.Lab.ExecuteAsync("UPDATE email_domains SET last_verified_at=clock_timestamp()-interval '73 hours'");
        Assert.Equal(RecipientStatus.Temporary, (await world.Store.ResolveAsync("info@mail.test", Ct)).Status);
        await world.Lab.ExecuteAsync("UPDATE email_domains SET last_verified_at=clock_timestamp()");
        await world.Lab.ExecuteAsync("UPDATE tenants SET active=false");
        Assert.Equal(RecipientStatus.Temporary, (await world.Store.ResolveAsync("info@mail.test", Ct)).Status);
        await world.Lab.ExecuteAsync("UPDATE mail_inbound_domains SET state=1");
        Assert.Equal((RecipientStatus.NotHosted, ""), await ResolveAsync(world, "info@mail.test"));
    }

    [Fact]
    public async Task The_policy_of_the_organization_is_read_with_its_defaults()
    {
        await using var world = await WorldAsync();
        var policy = await world.Store.ReadPolicyAsync(world.Tenant, Ct);
        Assert.Equal((true, 26_214_400L, false), (policy.ScanRequired, policy.MaximumMessageBytes, policy.DmarcRejectToJunk));
        Assert.Empty(policy.AllowedSenders);
        await world.Lab.ExecuteAsync($"""
            INSERT INTO mail_settings(tenant_id,malware_scan,max_message_bytes,dmarc_reject_to_junk,blocked_senders,accept_per_minute)
                VALUES ('{world.Tenant}',0,1048576,true,'{"{"}bad.test{"}"}',1)
            """);
        policy = await world.Store.ReadPolicyAsync(world.Tenant, Ct);
        Assert.Equal((false, 1_048_576L, true), (policy.ScanRequired, policy.MaximumMessageBytes, policy.DmarcRejectToJunk));
        Assert.Equal(["bad.test"], policy.BlockedSenders);
        Assert.Equal(ContentReservation.Reserved, await world.Store.ReserveAsync(world.Tenant, Guid.NewGuid(), Ct));
        Assert.Equal(ContentReservation.RateLimited, await world.Store.ReserveAsync(world.Tenant, Guid.NewGuid(), Ct));
        Assert.Equal(ContentReservation.Unavailable, await world.Store.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Ct));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_content"));
    }

    [Fact]
    public async Task A_message_reaches_every_mailbox_once_and_in_one_transaction()
    {
        await using var world = await WorldAsync();
        Assert.True(await world.DeliverAsync(["sales@mail.test", "anna@mail.test"]));
        Assert.True(await world.DeliverAsync(["anna@mail.test"], junk: true, subject: "Spam"));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>($"""
            SELECT count(*) FROM mail_entries e JOIN mail_folders f ON f.id=e.folder_id
            WHERE e.mailbox_id='{world.Anna}' AND f.name='INBOX' AND e.subject='Ciao'
            """));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>($"""
            SELECT count(*) FROM mail_entries e JOIN mail_folders f ON f.id=e.folder_id
            WHERE e.mailbox_id='{world.Anna}' AND f.name='Junk' AND e.subject='Spam'
            """));
        Assert.Equal(3L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_inbound_log WHERE dmarc='pass' AND scanned"));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_content WHERE stored AND refs=2"));

        // A mailbox that can no longer take it stops the whole delivery.
        var before = await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries");
        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET enabled=false WHERE id='{world.Anna}'");
        Assert.False(await world.DeliverAsync(["info@mail.test", "anna@mail.test"]));
        Assert.Equal(before, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_content WHERE NOT stored"));
    }

    [Fact]
    public async Task The_listener_role_reads_no_table()
    {
        await using var world = await WorldAsync();
        await using var source = NpgsqlDataSource.Create(world.Role);
        await PostgresMxRoleGuard.ValidateAsync(source, inbound: true, Ct);
        foreach (var table in new[] { "mail_mailboxes", "mail_entries", "mail_content", "mail_addresses", "email_domains" })
        {
            await using var command = source.CreateCommand($"SELECT count(*) FROM {table}");
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync())).SqlState);
        }
    }
}
