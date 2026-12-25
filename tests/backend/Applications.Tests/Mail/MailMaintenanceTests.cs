using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Retention and content removal (008-US-05) through the functions the maintenance role may run.</summary>
public sealed class MailMaintenanceTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class Clean : IContentScanner
    {
        public Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(ContentScanOutcome.Clean);
        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private int Objects(MailLab lab) => Directory.GetFiles(lab.Folder, "*", SearchOption.AllDirectories).Length;

    [Fact]
    public async Task Old_trash_and_deleted_mailboxes_are_purged_but_never_held_ones()
    {
        await using var lab = await MailLab.CreateAsync(ScopedConnection, schema);
        var tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        var anna = await lab.PrincipalAsync(tenant);
        var boxes = new Dictionary<string, Guid>();
        foreach (var name in new[] { "anna", "held", "gone", "aged" })
            boxes[name] = await lab.MailboxAsync(tenant, domain, name + "@mail.test", anna);
        await using var store = new PostgresMailboxStore(await lab.RoleAsync("rystem_mail_access"), lab.Content, new Clean());
        await store.ValidateAsync(Ct);
        async Task<Guid> Append(string box, string folder)
        {
            var context = new MailAccessContext(tenant, anna, boxes[box]);
            var id = (await store.ListFoldersAsync(context, Ct)).Single(x => x.Name == folder).Id;
            await store.AppendAsync(context, id, new(MailLab.Message(), MessageFlags.None, [], DateTimeOffset.UtcNow), Ct);
            return id;
        }
        foreach (var box in new[] { "anna", "held" })
        {
            await Append(box, "Trash");
            await Append(box, "Junk");
            await Append(box, "INBOX");
        }
        await Append("anna", "Trash");
        await Append("gone", "INBOX");
        await Append("aged", "INBOX");
        await lab.ExecuteAsync("UPDATE mail_entries SET added_at=clock_timestamp()-interval '31 days'");
        await lab.ExecuteAsync($"UPDATE mail_entries SET added_at=clock_timestamp()-interval '29 days' WHERE mailbox_id='{boxes["anna"]}' AND uid=2");
        await lab.ExecuteAsync($"UPDATE mail_mailboxes SET hold=true WHERE id='{boxes["held"]}'");
        await lab.ExecuteAsync($"UPDATE mail_mailboxes SET retention_days=30 WHERE id='{boxes["aged"]}'");
        await lab.ExecuteAsync($"UPDATE mail_entries SET internal_date=clock_timestamp()-interval '40 days' WHERE mailbox_id='{boxes["aged"]}'");
        await lab.ExecuteAsync($"""
            UPDATE mail_addresses SET mailbox_id=NULL, previous_mailbox_id='{boxes["gone"]}', released_at=clock_timestamp()-interval '31 days'
                WHERE address='gone@mail.test';
            UPDATE mail_mailboxes SET deleted_at=clock_timestamp()-interval '31 days' WHERE id='{boxes["gone"]}';
            """);

        await using var maintenance = new PostgresMailMaintenanceStore(await lab.RoleAsync("rystem_mail_maintenance"));
        await maintenance.ValidateAsync(Ct);
        var service = new MailMaintenanceService(maintenance, lab.Content);
        await service.RunAsync(Ct);

        // anna: the old Junk and Trash messages go, the recent Trash one and the INBOX stay.
        Assert.Equal(2L, await lab.ScalarAsync<long>($"SELECT count(*) FROM mail_entries WHERE mailbox_id='{boxes["anna"]}'"));
        Assert.Equal(3L, await lab.ScalarAsync<long>($"SELECT count(*) FROM mail_entries WHERE mailbox_id='{boxes["held"]}'"));
        Assert.Equal(0L, await lab.ScalarAsync<long>($"SELECT count(*) FROM mail_entries WHERE mailbox_id='{boxes["aged"]}'"));
        Assert.Equal(0L, await lab.ScalarAsync<long>($"SELECT count(*) FROM mail_mailboxes WHERE id='{boxes["gone"]}'"));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_addresses WHERE address='gone@mail.test'"));
        // Objects wait 7 days after the last reference is gone.
        Assert.Equal(9, Objects(lab));
        await lab.ExecuteAsync("UPDATE mail_content SET unreferenced_at=clock_timestamp()-interval '8 days' WHERE refs=0");
        await service.RunAsync(Ct);
        Assert.Equal(5, Objects(lab));
        Assert.Equal(5L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_content"));

        // An upload that never committed is removed the same way, object or not.
        var abandoned = Guid.NewGuid();
        await lab.Content.PutAsync(new(tenant, abandoned), new MemoryStream([1]), 10, Ct);
        await lab.ExecuteAsync($"""
            INSERT INTO mail_content(tenant_id,id,unreferenced_at) VALUES ('{tenant}','{abandoned}',clock_timestamp()-interval '8 days'),
                ('{tenant}','{Guid.NewGuid()}',clock_timestamp()-interval '8 days')
            """);
        await service.RunAsync(Ct);
        Assert.Equal(5, Objects(lab));
        Assert.Equal(5L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_content"));
    }
}
