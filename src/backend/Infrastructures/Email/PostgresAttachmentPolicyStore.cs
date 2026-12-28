using System.Text.Json;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>The policy through restricted functions in the tenant role and its scope.</summary>
public sealed class PostgresAttachmentPolicyStore(TenantDatabase database) : IAttachmentPolicyStore
{
    public async Task<VersionedAttachmentPolicy?> ReadAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        string? json;
        await using (var command = new NpgsqlCommand("SELECT rystem_admin_attachment_policy(@tenant,@actor,@version)::text",
            scope.Connection, scope.Transaction))
        {
            TransportSql.AddActor(command, actor);
            json = await command.ExecuteScalarAsync(ct) as string;
        }
        await scope.Transaction.CommitAsync(ct);
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        var value = document.RootElement;
        return new(AttachmentPolicy.TryCreate(value.GetProperty("malwareScan").GetString(),
                value.GetProperty("maxAttachmentsPerMessage").GetInt32(),
                value.GetProperty("maxBytesPerAttachment").GetInt64(),
                value.GetProperty("maxTotalBytesPerMessage").GetInt64())
            ?? throw new InvalidOperationException("Stored attachment policy is invalid."), value.GetProperty("version").GetInt64());
    }

    public async Task<AttachmentPolicyOutcome> SaveAsync(MembershipActor actor, AttachmentPolicy policy, long expectedVersion,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        int status;
        await using (var command = new NpgsqlCommand(
            "SELECT rystem_admin_attachment_policy_save(@tenant,@actor,@version,@expected,@scan,@count,@per,@total)",
            scope.Connection, scope.Transaction))
        {
            TransportSql.AddActor(command, actor);
            command.Parameters.AddWithValue("expected", expectedVersion);
            command.Parameters.AddWithValue("scan", policy.ScanName);
            command.Parameters.AddWithValue("count", policy.MaxAttachmentsPerMessage);
            command.Parameters.AddWithValue("per", policy.MaxBytesPerAttachment);
            command.Parameters.AddWithValue("total", policy.MaxTotalBytesPerMessage);
            status = await command.ExecuteScalarAsync(ct) as int? ??
                throw new InvalidOperationException("Attachment policy result unavailable.");
        }
        await scope.Transaction.CommitAsync(ct);
        return status switch
        {
            0 => AttachmentPolicyOutcome.Forbidden,
            1 => AttachmentPolicyOutcome.Done,
            4 => AttachmentPolicyOutcome.Invalid,
            5 => AttachmentPolicyOutcome.Conflict,
            _ => throw new InvalidOperationException("Unsupported attachment policy result.")
        };
    }
}
