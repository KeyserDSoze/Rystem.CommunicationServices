using System.Text;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>Removing stored content nothing needs any more (001-FR-018, 001-AC-07), with its own restricted role.</summary>
[Collection("DKIM signing")]
public sealed class ContentRetentionTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private Task<AttachmentLab> LabAsync() => AttachmentLab.CreateAsync(ScopedConnection, schema);

    private static IContentDeleter Deleter(AttachmentLab lab) => ContentStorageConfiguration.CreateDeleter(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            // Removing content needs no key.
            ["ContentStorage:Mode"] = "Local", ["ContentStorage:Local:Path"] = lab.Folder
        }).Build(), production: false)!;

    private static async Task<(ContentRetentionService Service, PostgresContentRetentionStore Store)> RetentionAsync(
        AttachmentLab lab, IContentDeleter? deleter = null)
    {
        var store = new PostgresContentRetentionStore(await lab.Mail.RoleAsync(AttachmentLab.RetentionFunctions));
        await store.ValidateAsync(lab.Mail.Source, lab.Mail.Database, Ct);
        return (new(store, deleter ?? Deleter(lab)), store);
    }

    private static Task<Guid> UploadAsync(AttachmentLab lab, string name) =>
        lab.ReadyAsync(Encoding.ASCII.GetBytes("content of " + name), name + ".txt", "text/plain", name);

    private static Task<string> RowsAsync(AttachmentLab lab) => lab.Mail.ScalarAsync<string>("""
        SELECT COALESCE(string_agg(concat_ws(':', content_sha256, state, (content_deleted_at IS NOT NULL)::int,
            (file_name IS NOT NULL)::int), ',' ORDER BY created_at), '') FROM email_uploads
        """);

    private static string Row(string name, string state, bool removed) =>
        $"{AttachmentLab.Sha256(Encoding.ASCII.GetBytes("content of " + name))}:{state}:{(removed ? "1:0" : "0:1")}";

    [Fact]
    public async Task A_completion_that_never_arrived_removes_the_file_and_the_record()
    {
        await using var lab = await LabAsync();
        var data = Encoding.ASCII.GetBytes("never arrived");
        var (status, _, _) = await lab.SendAsync(lab.Upload(data), lab.Faulty(UploadFault.NeverArrived));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, status);
        Assert.Empty(lab.Objects());
        Assert.Equal(0, await lab.CountAsync());
        await lab.ReadyAsync(data);
    }

    [Fact]
    public async Task While_the_database_cannot_be_reached_the_file_is_left_to_the_cleanup()
    {
        await using var lab = await LabAsync();
        var data = Encoding.ASCII.GetBytes("database gone");
        var (status, _, _) = await lab.SendAsync(lab.Upload(data), lab.Faulty(UploadFault.DatabaseGone));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, status);
        Assert.Single(lab.Objects());
        var (again, body, _) = await lab.SendAsync(lab.Upload(data));
        Assert.Equal((System.Net.HttpStatusCode.Conflict, "upload_in_progress"), (again, body.GetProperty("code").GetString()));

        // As after the fifteen minutes an upload has.
        await lab.Mail.ExecuteAsync("UPDATE email_uploads SET receive_until=clock_timestamp()");
        var (retention, store) = await RetentionAsync(lab);
        await using var _ = store;
        Assert.Equal(1, (await retention.RunCycleAsync(Ct)).Deleted);
        Assert.Empty(lab.Objects());
    }

    [Fact]
    public async Task What_nothing_needs_is_removed_once_and_what_is_still_usable_stays()
    {
        await using var lab = await LabAsync();
        var expired = await UploadAsync(lab, "expired");
        var deleted = await UploadAsync(lab, "deleted");
        var abandoned = await UploadAsync(lab, "abandoned");
        lab.Clamd.Answer = "stream: Eicar FOUND";
        await lab.SendAsync(lab.Upload(Encoding.ASCII.GetBytes("content of infected"), "infected.txt", "text/plain", "infected"));
        lab.Clamd.Answer = "stream: OK";
        var fresh = await UploadAsync(lab, "fresh");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET expires_at=clock_timestamp() WHERE id='{expired}'");
        await lab.SendAsync(lab.Request(HttpMethod.Delete, $"{AttachmentLab.Uploads}/{deleted}"));
        // The object was written and the row never completed.
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET state='receiving', envelope=NULL, scan_verdict=NULL, "
            + $"receive_until=clock_timestamp() WHERE id='{abandoned}'");
        Assert.Equal(4, lab.Objects().Length);

        var (retention, store) = await RetentionAsync(lab);
        await using var _ = store;
        var result = await retention.RunCycleAsync(Ct);
        Assert.Equal((4, 0), (result.Deleted, result.Failed));
        Assert.Single(lab.Objects());
        Assert.Equal(string.Join(",", Row("expired", "expired", true), Row("deleted", "deleted", true),
            Row("abandoned", "deleted", true), Row("infected", "rejected", true), Row("fresh", "ready", false)), await RowsAsync(lab));
        Assert.Equal(0, (await retention.RunCycleAsync(Ct)).Deleted);

        // The record goes once it has expired.
        await lab.Mail.ExecuteAsync("UPDATE email_uploads SET expires_at=clock_timestamp() WHERE content_deleted_at IS NOT NULL");
        await retention.RunCycleAsync(Ct);
        Assert.Equal(Row("fresh", "ready", false), await RowsAsync(lab));
        Assert.NotEqual(Guid.Empty, fresh);
    }

    [Fact]
    public async Task Content_of_an_accepted_message_stays_until_its_payload_is_purged_and_the_record_until_it_is_deleted()
    {
        await using var lab = await LabAsync();
        var used = await UploadAsync(lab, "used");
        var message = await lab.Mail.EnqueueAsync("message");
        await lab.Mail.ExecuteAsync($"INSERT INTO email_outbox_attachments(tenant_id,message_id,ordinal,upload_id) "
            + $"VALUES ('{lab.Mail.TenantId}','{message}',1,'{used}')");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET expires_at=clock_timestamp() WHERE id='{used}'");
        await lab.SendAsync(lab.Request(HttpMethod.Delete, $"{AttachmentLab.Uploads}/{used}"));
        var (retention, store) = await RetentionAsync(lab);
        await using var _ = store;
        Assert.Equal(0, (await retention.RunCycleAsync(Ct)).Deleted);
        Assert.Single(lab.Objects());

        await lab.Mail.ExecuteAsync($"UPDATE email_outbox SET recipients=NULL,subject=NULL,text_body=NULL,payload_purged_at=clock_timestamp(),"
            + $"state='sent',completed_at=clock_timestamp() WHERE id='{message}'");
        Assert.Equal(1, (await retention.RunCycleAsync(Ct)).Deleted);
        Assert.Empty(lab.Objects());
        // The link keeps the record, so a replayed send is still recognized.
        Assert.Equal(Row("used", "deleted", true), await RowsAsync(lab));
        await lab.Mail.ExecuteAsync($"DELETE FROM email_outbox WHERE id='{message}'");
        await retention.RunCycleAsync(Ct);
        Assert.Equal("", await RowsAsync(lab));
    }

    private sealed class FailsOnce(IContentDeleter inner) : IContentDeleter
    {
        private int calls;
        public Task DeleteAsync(ContentKey key, CancellationToken ct) =>
            Interlocked.Increment(ref calls) == 1 ? throw new ContentUnavailableException() : inner.DeleteAsync(key, ct);
    }

    [Fact]
    public async Task A_delete_the_store_refuses_is_tried_again_later()
    {
        await using var lab = await LabAsync();
        var id = await UploadAsync(lab, "later");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET expires_at=clock_timestamp() WHERE id='{id}'");
        var (retention, store) = await RetentionAsync(lab, new FailsOnce(Deleter(lab)));
        await using var _ = store;
        var first = await retention.RunCycleAsync(Ct);
        Assert.Equal((0, 1), (first.Deleted, first.Failed));
        Assert.Single(lab.Objects());
        // Claimed for a while, then offered again.
        Assert.Equal(0, (await retention.RunCycleAsync(Ct)).Deleted);
        await lab.Mail.ExecuteAsync("UPDATE email_uploads SET claimed_until=clock_timestamp()");
        Assert.Equal(1, (await retention.RunCycleAsync(Ct)).Deleted);
        Assert.Empty(lab.Objects());
    }

    [Fact]
    public async Task Only_the_dedicated_role_runs_it_and_the_retention_worker_of_a_host_does()
    {
        await using var lab = await LabAsync();
        var id = await UploadAsync(lab, "worker");
        await lab.Mail.ExecuteAsync($"UPDATE email_uploads SET expires_at=clock_timestamp() WHERE id='{id}'");
        foreach (var functions in new[] { AttachmentLab.UploadFunctions, "rystem_content_retention_claim(integer)" })
        {
            await using var impostor = new PostgresContentRetentionStore(await lab.Mail.RoleAsync(functions));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                impostor.ValidateAsync(lab.Mail.Source, lab.Mail.Database, Ct));
        }
        using var client = lab.Start(("EmailOutbox:RetentionEnabled", "true"),
            ("ConnectionStrings:PostgresOutboxRetention", await lab.Mail.RoleAsync("rystem_api_key_outbox_retention()")),
            ("ConnectionStrings:PostgresContentRetention", await lab.Mail.RoleAsync(AttachmentLab.RetentionFunctions)));
        for (var i = 0; i < 100 && lab.Objects().Length > 0; i++) await Task.Delay(100);
        Assert.Empty(lab.Objects());
    }
}
