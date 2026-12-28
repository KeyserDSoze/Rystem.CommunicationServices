using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Templated mail through the same enqueue login, so one validated capability covers both forms.</summary>
public sealed partial class PostgresEmailOutboxStore : ITemplateSendStore
{
    private const string FenceArguments = "@tenant,@key,@sender,@domain,@address,@name,@tv,@sv,@dv,@group,@gv";

    public async Task<TemplatedSendResult> ReplayAsync(ApiKeySendFence fence, string idempotencyKey, byte[] requestFingerprint,
        CancellationToken ct)
    {
        await using var command = Templated($"""
            SELECT * FROM rystem_api_key_outbox_template_replay({FenceArguments},@idempotency,@request)
            """, fence);
        command.Parameters.AddWithValue("idempotency", idempotencyKey);
        command.Parameters.AddWithValue("request", requestFingerprint);
        return await ResultAsync(command, ct);
    }

    public async Task<PublishedTemplate?> ReadAsync(ApiKeySendFence fence, Guid templateId, int? version, CancellationToken ct)
    {
        await using var command = Templated($"""
            SELECT * FROM rystem_api_key_outbox_template_read({FenceArguments},@template,@version)
            """, fence);
        command.Parameters.AddWithValue("template", templateId);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Integer, (object?)version ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetInt32(0), new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)))
            : null;
    }

    public async Task<TemplatedSendResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, Guid templateId,
        int version, byte[] requestFingerprint, CancellationToken ct)
    {
        if (fence.SenderId != submission.SenderId || !string.Equals(fence.Address, submission.From, StringComparison.Ordinal))
            return new(TemplatedSendStatus.Denied);
        await using var command = Templated($"""
            SELECT * FROM rystem_api_key_outbox_template_enqueue({FenceArguments},
                @idempotency,@fingerprint,@recipients,@subject,@body,@html,@fingerprint_version,
                @to_count,@cc_count,@reply_to,@template,@version,@request,
                @unsubscribe_mode,@unsubscribe_url,@unsubscribe_mailto,@unsubscribe_hash)
            """);
        Bind(command, fence, submission);
        command.Parameters.AddWithValue("template", templateId);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("request", requestFingerprint);
        return await ResultAsync(command, ct, submission);
    }

    private NpgsqlCommand Templated(string sql, ApiKeySendFence? fence = null)
    {
        if (!validated || !templates)
            throw new InvalidOperationException("The template enqueue database role has not been validated.");
        var command = source.CreateCommand(sql);
        if (fence is not null) BindFence(command, fence);
        return command;
    }

    private static async Task<TemplatedSendResult> ResultAsync(NpgsqlCommand command, CancellationToken ct,
        EmailSubmission? submission = null)
    {
        NpgsqlDataReader opened;
        try
        {
            opened = submission is null ? await command.ExecuteReaderAsync(ct)
                : await ContentSql.ExecuteAsync(command, submission, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == ContentSql.SenderRenamed)
        { return new(TemplatedSendStatus.ContentUnchecked); }
        catch (PostgresException ex) when (AttachmentRefusal(ex) is { } unfit)
        { return new(Enum.Parse<TemplatedSendStatus>(unfit.ToString())); }
        catch (PostgresException ex) when (ex.SqlState == SubscriptionInactive) { return new(TemplatedSendStatus.SubscriptionInactive); }
        catch (PostgresException ex) when (ex.SqlState == ServiceAreas.Archived) { return new(TemplatedSendStatus.ServiceArchived); }
        catch (PostgresException ex) when (SendingSql.Refusal(ex) is { } refusal)
        { return new(TemplatedSendStatus.SendingRefused, Refusal: refusal); }
        await using var reader = opened;
        if (!await reader.ReadAsync(ct)) return new(TemplatedSendStatus.Denied);
        Guid? message = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        int? version = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        return reader.GetInt32(0) switch
        {
            1 when message is not null => new(TemplatedSendStatus.Enqueued, message, version),
            2 when message is not null => new(TemplatedSendStatus.Duplicate, message, version),
            3 => new(TemplatedSendStatus.Conflict),
            4 => new(TemplatedSendStatus.Throttled),
            5 => new(TemplatedSendStatus.CapacityExceeded),
            6 => new(TemplatedSendStatus.RecipientSuppressed),
            7 => new(TemplatedSendStatus.TransportNotConfigured),
            8 => new(TemplatedSendStatus.Unavailable),
            9 => new(TemplatedSendStatus.New),
            10 => new(TemplatedSendStatus.SenderDomainNotReady),
            11 => new(TemplatedSendStatus.RecipientUnsubscribed),
            12 => new(TemplatedSendStatus.UnsubscribeUnavailable),
            _ => new(TemplatedSendStatus.Denied)
        };
    }
}
