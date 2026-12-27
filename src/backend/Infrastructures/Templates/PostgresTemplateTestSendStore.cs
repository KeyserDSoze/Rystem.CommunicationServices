using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Templates;

/// <summary>Stores a rendered template test through its restricted function, in the tenant role and its scope.</summary>
public sealed class PostgresTemplateTestSendStore(TenantDatabase database) : ITemplateTestSendStore
{
    public async Task<TemplateTestResult?> ReplayAsync(MembershipActor actor, EmailSubmission submission,
        byte[] requestFingerprint, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand(
            "SELECT * FROM rystem_admin_outbox_test_replay(@tenant, @actor, @version, @idempotency, @request)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("idempotency", submission.IdempotencyKey);
        command.Parameters.AddWithValue("request", requestFingerprint);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(TemplateTestStatus.Forbidden);
        return reader.GetInt32(0) switch
        {
            9 => null,
            0 => new(TemplateTestStatus.Enqueued, reader.GetGuid(1)),
            13 => new(TemplateTestStatus.RequestReused),
            _ => new(TemplateTestStatus.Forbidden)
        };
    }

    public async Task<TemplateTestResult> EnqueueAsync(MembershipActor actor, EmailSubmission submission,
        TemplateTestOrigin origin, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT * FROM rystem_admin_outbox_template_test_enqueue(@tenant, @actor, @version, @sender, @address,
                @idempotency, @fingerprint, @recipient, @subject, @text, @html, @template, @number, @revision, @request)
            """, scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("sender", submission.SenderId);
        command.Parameters.AddWithValue("address", submission.From);
        command.Parameters.AddWithValue("idempotency", submission.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint", submission.CopyFingerprint());
        command.Parameters.AddWithValue("recipient", submission.Recipients[0]);
        command.Parameters.AddWithValue("subject", submission.Subject);
        command.Parameters.AddWithValue("text", submission.TextBody!);
        command.Parameters.Add(new NpgsqlParameter("html", NpgsqlDbType.Text)
        { Value = (object?)submission.HtmlBody ?? DBNull.Value });
        command.Parameters.AddWithValue("template", origin.TemplateId);
        command.Parameters.AddWithValue("number", origin.Version);
        command.Parameters.AddWithValue("revision", origin.Revision);
        command.Parameters.AddWithValue("request", origin.RequestFingerprint);
        int status;
        Guid? message = null;
        TimeSpan? retry = null;
        NpgsqlDataReader opened;
        try { opened = await ContentSql.ExecuteAsync(command, submission, ct); }
        catch (PostgresException ex) when (ex.SqlState == ContentSql.SenderRenamed)
        { return new(TemplateTestStatus.ContentUnchecked); }
        catch (PostgresException ex) when (ex.SqlState == PostgresEmailOutboxStore.SubscriptionInactive)
        { return new(TemplateTestStatus.SubscriptionInactive); }
        catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived)
        { return new(TemplateTestStatus.ServiceArchived); }
        catch (PostgresException ex) when (SendingSql.Refusal(ex) is { } refusal)
        { return new(TemplateTestStatus.SendingRefused, Refusal: refusal); }
        await using (var reader = opened)
        {
            if (!await reader.ReadAsync(ct)) return new(TemplateTestStatus.Forbidden);
            status = reader.GetInt32(0);
            if (!reader.IsDBNull(1)) message = reader.GetGuid(1);
            if (!reader.IsDBNull(2)) retry = TimeSpan.FromSeconds(Math.Max(1, reader.GetInt32(2)));
        }
        if (status == 0) await scope.Transaction.CommitAsync(ct);
        return new(status switch
        {
            0 => TemplateTestStatus.Enqueued,
            2 => TemplateTestStatus.SenderNotReady,
            3 => TemplateTestStatus.TransportNotConfigured,
            4 => TemplateTestStatus.RecipientSuppressed,
            5 => TemplateTestStatus.SendingOnHold,
            6 => TemplateTestStatus.LimitReached,
            7 => TemplateTestStatus.Throttled,
            8 => TemplateTestStatus.CapacityExceeded,
            9 => TemplateTestStatus.RecipientInvalid,
            10 => TemplateTestStatus.SenderNotAllowed,
            11 => TemplateTestStatus.TemplateUnavailable,
            12 => TemplateTestStatus.VersionConflict,
            13 => TemplateTestStatus.RequestReused,
            14 => TemplateTestStatus.NotFound,
            15 => TemplateTestStatus.SenderDomainNotReady,
            _ => TemplateTestStatus.Forbidden
        }, message, retry);
    }
}
