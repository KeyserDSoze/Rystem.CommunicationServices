using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Templates;

/// <summary>Templates under row-level security. Every operation locks the organization first, which also serializes
/// it with the enqueue of templated mail.</summary>
public sealed class PostgresTemplateStore(TenantDatabase database) : ITemplateStore
{
    private const int MaximumTemplates = 100;
    private const int MaximumTemplatesEver = 1000;
    private const int MaximumVersions = 100;

    /// <summary>Fails startup when templates are enabled and the tenant login lacks their grants.</summary>
    public async Task ValidateAsync(CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(Guid.NewGuid(), ct);
        await using var command = new NpgsqlCommand("""
            SELECT bool_and(CASE WHEN g.column_name IS NULL THEN has_table_privilege(current_user, g.table_name, g.privilege)
                ELSE has_column_privilege(current_user, g.table_name, g.column_name, g.privilege) END)
            FROM (VALUES
                ('email_templates',NULL,'SELECT'),('email_template_versions',NULL,'SELECT'),('email_template_contents',NULL,'SELECT'),
                ('email_template_senders',NULL,'SELECT'),('email_template_keys',NULL,'SELECT'),('email_template_audit',NULL,'SELECT'),
                ('email_templates','tenant_id','INSERT'),('email_templates','id','INSERT'),('email_templates','name','INSERT'),
                ('email_templates','current_version','UPDATE'),('email_templates','all_senders','UPDATE'),
                ('email_templates','all_keys','UPDATE'),('email_templates','archived','UPDATE'),('email_templates','revision','UPDATE'),
                ('email_template_versions','tenant_id','INSERT'),('email_template_versions','template_id','INSERT'),
                ('email_template_versions','number','INSERT'),('email_template_versions','revision','INSERT'),
                ('email_template_versions','sample_variables','INSERT'),('email_template_versions','state','UPDATE'),
                ('email_template_versions','revision','UPDATE'),('email_template_versions','sample_variables','UPDATE'),
                ('email_template_versions','published_at','UPDATE'),('email_template_versions','published_by','UPDATE'),
                ('email_template_versions',NULL,'DELETE'),('email_template_contents',NULL,'INSERT'),
                ('email_template_contents','subject','UPDATE'),('email_template_contents','html_body','UPDATE'),
                ('email_template_contents','text_body','UPDATE'),('email_template_contents','text_generated','UPDATE'),
                ('email_template_contents',NULL,'DELETE'),('email_template_senders',NULL,'INSERT'),
                ('email_template_senders',NULL,'DELETE'),('email_template_keys',NULL,'INSERT'),
                ('email_template_keys',NULL,'DELETE'),('email_template_audit',NULL,'INSERT')
            ) g(table_name, column_name, privilege)
            """, scope.Connection, scope.Transaction);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("PostgresTenant lacks the grants of the enabled email templates.");
    }

    public async Task<TemplateListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        await using var command = Command(scope, $"""
            {SummaryQuery} WHERE t.tenant_id=@tenant AND (@after IS NULL OR t.id>@after)
                AND (@service IS NULL OR t.service_id=@service) ORDER BY t.id LIMIT @limit
            """, actor.TenantId);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var result = new List<TemplateSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(Summary(reader));
        return new(DomainStatus.Success, result);
    }

    public async Task<TemplateResult> GetAsync(MembershipActor actor, Guid templateId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var template = await ReadAsync(scope, actor.TenantId, templateId, ct);
        return template is null ? new(DomainStatus.NotFound) : new(DomainStatus.Success, template);
    }

    public async Task<TemplateVersionResult> GetVersionAsync(MembershipActor actor, Guid templateId, int number, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        var version = await ReadVersionAsync(scope, actor.TenantId, templateId, number, ct);
        return version is null ? new(DomainStatus.NotFound) : new(DomainStatus.Success, version);
    }

    public async Task<TemplateResult> CreateAsync(MembershipActor actor, Guid templateId, string name, CancellationToken ct,
        Guid? serviceId = null)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        switch (await ServiceAreas.StateAsync(scope, actor.TenantId, serviceId, ct))
        {
            case ServiceAreaState.Unknown: return new(DomainStatus.NotFound);
            case ServiceAreaState.Archived: return new(DomainStatus.Conflict, Reason: DomainReason.ServiceArchived);
        }
        // Names are each service's own; the limits are the organization's.
        await using (var count = Command(scope, """
            SELECT count(*) FILTER (WHERE NOT archived), count(*), COALESCE(bool_or(name=@name AND NOT archived
                AND service_id = COALESCE(@service, (SELECT s.id FROM organization_services s
                    WHERE s.tenant_id=@tenant AND s.is_default))), false)
            FROM email_templates WHERE tenant_id=@tenant
            """, actor.TenantId))
        {
            count.Parameters.AddWithValue("name", name);
            count.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
            await using var reader = await count.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            if (reader.GetBoolean(2)) return new(DomainStatus.Conflict, Reason: DomainReason.AlreadyExists);
            if (reader.GetInt64(0) >= MaximumTemplates || reader.GetInt64(1) >= MaximumTemplatesEver)
                return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
        }
        await using (var insert = Command(scope,
            "INSERT INTO email_templates(tenant_id,id,name,service_id) VALUES (@tenant,@id,@name,@service)",
            actor.TenantId, templateId))
        {
            insert.Parameters.AddWithValue("name", name);
            insert.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await AuditAsync(scope, actor, templateId, null, "template.created", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateResult> CreateDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        int? fromVersion, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (template!.Summary.Revision != expectedRevision) return Stale();
        if (template.Summary.DraftVersion is not null) return new(DomainStatus.Conflict, Reason: DomainReason.AlreadyExists);
        if (fromVersion is int source && template.Versions.All(x => x.Number != source)) return new(DomainStatus.NotFound);
        if (template.Versions.Count >= MaximumVersions) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
        var number = template.Versions.Count == 0 ? 1 : template.Versions.Max(x => x.Number) + 1;
        var revision = await BumpAsync(scope, actor.TenantId, templateId, ct);
        await using (var insert = Command(scope, """
            INSERT INTO email_template_versions(tenant_id,template_id,number,revision,sample_variables)
            VALUES (@tenant,@id,@number,@revision,(SELECT sample_variables FROM email_template_versions
                WHERE tenant_id=@tenant AND template_id=@id AND number=@source))
            """, actor.TenantId, templateId))
        {
            insert.Parameters.AddWithValue("number", number);
            insert.Parameters.AddWithValue("revision", revision);
            insert.Parameters.AddWithValue("source", NpgsqlDbType.Integer, (object?)fromVersion ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }
        if (fromVersion is int from)
        {
            // A generated text part is left out, so that publishing derives it from the edited HTML.
            await using var copy = Command(scope, """
                INSERT INTO email_template_contents(tenant_id,template_id,number,locale,subject,html_body,text_body)
                SELECT tenant_id,template_id,@number,locale,subject,html_body,CASE WHEN text_generated THEN NULL ELSE text_body END
                FROM email_template_contents WHERE tenant_id=@tenant AND template_id=@id AND number=@source
                """, actor.TenantId, templateId);
            copy.Parameters.AddWithValue("number", number);
            copy.Parameters.AddWithValue("source", from);
            await copy.ExecuteNonQueryAsync(ct);
        }
        await AuditAsync(scope, actor, templateId, number, "template.draft_created", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateVersionResult> SaveDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        TemplateContent content, string? sampleVariables, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (Draft(template!) is not { } draft) return new(DomainStatus.NotFound);
        if (draft.Revision != expectedRevision) return new(DomainStatus.Conflict, Reason: DomainReason.VersionConflict);
        var revision = await BumpAsync(scope, actor.TenantId, templateId, ct);
        await using (var update = Command(scope, """
            UPDATE email_template_versions SET revision=@revision,sample_variables=@sample
            WHERE tenant_id=@tenant AND template_id=@id AND number=@number
            """, actor.TenantId, templateId))
        {
            update.Parameters.AddWithValue("number", draft.Number);
            update.Parameters.AddWithValue("revision", revision);
            update.Parameters.AddWithValue("sample", NpgsqlDbType.Text, (object?)sampleVariables ?? DBNull.Value);
            await update.ExecuteNonQueryAsync(ct);
        }
        await WriteContentAsync(scope, actor.TenantId, templateId, draft.Number, content, ct);
        await AuditAsync(scope, actor, templateId, draft.Number, "template.draft_saved", ct);
        var saved = await ReadVersionAsync(scope, actor.TenantId, templateId, draft.Number, ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, saved);
    }

    public async Task<TemplateResult> DeleteDraftAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (Draft(template!) is not { } draft) return new(DomainStatus.NotFound);
        if (draft.Revision != expectedRevision) return Stale();
        foreach (var table in new[] { "email_template_contents", "email_template_versions" })
        {
            await using var delete = Command(scope,
                $"DELETE FROM {table} WHERE tenant_id=@tenant AND template_id=@id AND number=@number", actor.TenantId, templateId);
            delete.Parameters.AddWithValue("number", draft.Number);
            await delete.ExecuteNonQueryAsync(ct);
        }
        await BumpAsync(scope, actor.TenantId, templateId, ct);
        await AuditAsync(scope, actor, templateId, draft.Number, "template.draft_deleted", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateResult> PublishAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        TemplateContent content, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (Draft(template!) is not { } draft) return new(DomainStatus.NotFound);
        if (draft.Revision != expectedRevision) return Stale();
        await WriteContentAsync(scope, actor.TenantId, templateId, draft.Number, content, ct);
        await using (var publish = Command(scope, """
            UPDATE email_template_versions SET state='published',published_at=clock_timestamp(),published_by=@actor
            WHERE tenant_id=@tenant AND template_id=@id AND number=@number
            """, actor.TenantId, templateId))
        {
            publish.Parameters.AddWithValue("number", draft.Number);
            publish.Parameters.AddWithValue("actor", actor.AdministratorId);
            await publish.ExecuteNonQueryAsync(ct);
        }
        await SetCurrentAsync(scope, actor.TenantId, templateId, draft.Number, ct);
        await AuditAsync(scope, actor, templateId, draft.Number, "template.published", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateResult> ActivateAsync(MembershipActor actor, Guid templateId, long expectedRevision, int number,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (template!.Summary.Revision != expectedRevision) return Stale();
        if (template.Versions.FirstOrDefault(x => x.Number == number) is not { } version) return new(DomainStatus.NotFound);
        if (version.State != TemplateVersionState.Published) return new(DomainStatus.Conflict);
        await SetCurrentAsync(scope, actor.TenantId, templateId, number, ct);
        await AuditAsync(scope, actor, templateId, number, "template.activated", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateResult> RetireAsync(MembershipActor actor, Guid templateId, long expectedRevision, int number,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (template!.Summary.Revision != expectedRevision) return Stale();
        if (template.Versions.FirstOrDefault(x => x.Number == number) is not { } version) return new(DomainStatus.NotFound);
        if (version.State != TemplateVersionState.Published || template.Summary.CurrentVersion == number)
            return new(DomainStatus.Conflict);
        await using (var retire = Command(scope, """
            UPDATE email_template_versions SET state='retired' WHERE tenant_id=@tenant AND template_id=@id AND number=@number
            """, actor.TenantId, templateId))
        {
            retire.Parameters.AddWithValue("number", number);
            await retire.ExecuteNonQueryAsync(ct);
        }
        await BumpAsync(scope, actor.TenantId, templateId, ct);
        await AuditAsync(scope, actor, templateId, number, "template.retired", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateResult> SetUsageAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        TemplateUsage usage, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (template!.Summary.Revision != expectedRevision) return Stale();
        var restrictions = new[]
        {
            (Table: "email_template_senders", Column: "sender_id", Source: "email_senders", Ids: usage.SenderIds.ToArray()),
            (Table: "email_template_keys", Column: "key_id", Source: "email_api_keys", Ids: usage.KeyIds.ToArray())
        };
        foreach (var restriction in restrictions)
        {
            // Only those of the template's service exist for it.
            await using var known = Command(scope,
                $"SELECT count(*) FROM {restriction.Source} WHERE tenant_id=@tenant AND id=ANY(@ids) AND service_id=@service",
                actor.TenantId);
            known.Parameters.AddWithValue("ids", restriction.Ids);
            known.Parameters.AddWithValue("service", template.Summary.ServiceId);
            if ((long)(await known.ExecuteScalarAsync(ct))! != restriction.Ids.Length) return new(DomainStatus.NotFound);
        }
        foreach (var restriction in restrictions)
        {
            await using (var delete = Command(scope,
                $"DELETE FROM {restriction.Table} WHERE tenant_id=@tenant AND template_id=@id", actor.TenantId, templateId))
                await delete.ExecuteNonQueryAsync(ct);
            await using var insert = Command(scope,
                $"INSERT INTO {restriction.Table}(tenant_id,template_id,{restriction.Column}) SELECT @tenant,@id,unnest(@ids)",
                actor.TenantId, templateId);
            insert.Parameters.AddWithValue("ids", restriction.Ids);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using (var update = Command(scope, """
            UPDATE email_templates SET all_senders=@senders,all_keys=@keys,revision=revision+1 WHERE tenant_id=@tenant AND id=@id
            """, actor.TenantId, templateId))
        {
            update.Parameters.AddWithValue("senders", usage.AllSenders);
            update.Parameters.AddWithValue("keys", usage.AllKeys);
            await update.ExecuteNonQueryAsync(ct);
        }
        await AuditAsync(scope, actor, templateId, null, "template.usage_changed", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    public async Task<TemplateResult> ArchiveAsync(MembershipActor actor, Guid templateId, long expectedRevision,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var (status, template) = await OpenAsync(scope, actor, templateId, ct);
        if (status is { } refused) return new(refused);
        if (template!.Summary.Revision != expectedRevision) return Stale();
        await using (var archive = Command(scope,
            "UPDATE email_templates SET archived=true,revision=revision+1 WHERE tenant_id=@tenant AND id=@id",
            actor.TenantId, templateId))
            await archive.ExecuteNonQueryAsync(ct);
        await AuditAsync(scope, actor, templateId, null, "template.archived", ct);
        return await CommitAsync(scope, actor.TenantId, templateId, ct);
    }

    private const string SummaryQuery = """
        SELECT t.id,t.name,t.current_version,(SELECT v.number FROM email_template_versions v
            WHERE v.tenant_id=t.tenant_id AND v.template_id=t.id AND v.state='draft'),t.archived,t.revision,t.service_id
        FROM email_templates t
        """;

    /// <summary>The template a change applies to; archived ones accept none.</summary>
    private static async Task<(DomainStatus? Refused, StoredTemplate? Template)> OpenAsync(TenantTransaction scope,
        MembershipActor actor, Guid templateId, CancellationToken ct)
    {
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var template = await ReadAsync(scope, actor.TenantId, templateId, ct);
        if (template is null) return (DomainStatus.NotFound, null);
        return template.Summary.Archived ? (DomainStatus.Conflict, null) : (null, template);
    }

    private static TemplateVersionSummary? Draft(StoredTemplate template) =>
        template.Versions.FirstOrDefault(x => x.State == TemplateVersionState.Draft);

    private static TemplateResult Stale() => new(DomainStatus.Conflict, Reason: DomainReason.VersionConflict);

    private static async Task<StoredTemplate?> ReadAsync(TenantTransaction scope, Guid tenant, Guid id, CancellationToken ct)
    {
        TemplateSummary summary;
        await using (var command = Command(scope, $"{SummaryQuery} WHERE t.tenant_id=@tenant AND t.id=@id", tenant, id))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            summary = Summary(reader);
        }
        TemplateUsage usage;
        await using (var command = Command(scope, """
            SELECT t.all_senders,
                ARRAY(SELECT s.sender_id FROM email_template_senders s WHERE s.tenant_id=t.tenant_id AND s.template_id=t.id ORDER BY 1),
                t.all_keys,
                ARRAY(SELECT k.key_id FROM email_template_keys k WHERE k.tenant_id=t.tenant_id AND k.template_id=t.id ORDER BY 1)
            FROM email_templates t WHERE t.tenant_id=@tenant AND t.id=@id
            """, tenant, id))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            usage = new(reader.GetBoolean(0), reader.GetFieldValue<Guid[]>(1), reader.GetBoolean(2), reader.GetFieldValue<Guid[]>(3));
        }
        var versions = new List<TemplateVersionSummary>();
        await using (var command = Command(scope, """
            SELECT number,state,revision,published_at FROM email_template_versions
            WHERE tenant_id=@tenant AND template_id=@id ORDER BY number
            """, tenant, id))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) versions.Add(Version(reader));
        }
        return new(summary, usage, versions);
    }

    private static async Task<StoredTemplateVersion?> ReadVersionAsync(TenantTransaction scope, Guid tenant, Guid id, int number,
        CancellationToken ct)
    {
        await using var command = Command(scope, """
            SELECT v.number,v.state,v.revision,v.published_at,v.sample_variables,c.subject,c.html_body,c.text_body,c.text_generated
            FROM email_template_versions v LEFT JOIN email_template_contents c
                ON c.tenant_id=v.tenant_id AND c.template_id=v.template_id AND c.number=v.number AND c.locale=''
            WHERE v.tenant_id=@tenant AND v.template_id=@id AND v.number=@number
            """, tenant, id);
        command.Parameters.AddWithValue("number", number);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var content = reader.IsDBNull(5) ? null : new TemplateContent(reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetBoolean(8));
        return new(Version(reader), content, reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private static TemplateSummary Summary(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
        reader.GetBoolean(4), reader.GetInt64(5), reader.GetGuid(6));

    private static TemplateVersionSummary Version(NpgsqlDataReader reader) => new(reader.GetInt32(0),
        reader.GetString(1) switch
        {
            "draft" => TemplateVersionState.Draft,
            "published" => TemplateVersionState.Published,
            _ => TemplateVersionState.Retired
        },
        reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));

    private static async Task WriteContentAsync(TenantTransaction scope, Guid tenant, Guid id, int number, TemplateContent content,
        CancellationToken ct)
    {
        await using var command = Command(scope, """
            INSERT INTO email_template_contents(tenant_id,template_id,number,subject,html_body,text_body,text_generated)
            VALUES (@tenant,@id,@number,@subject,@html,@text,@generated)
            ON CONFLICT (tenant_id,template_id,number,locale) DO UPDATE SET subject=excluded.subject,
                html_body=excluded.html_body,text_body=excluded.text_body,text_generated=excluded.text_generated
            """, tenant, id);
        command.Parameters.AddWithValue("number", number);
        command.Parameters.AddWithValue("subject", content.Subject);
        command.Parameters.AddWithValue("html", NpgsqlDbType.Text, (object?)content.Html ?? DBNull.Value);
        command.Parameters.AddWithValue("text", NpgsqlDbType.Text, (object?)content.Text ?? DBNull.Value);
        command.Parameters.AddWithValue("generated", content.TextGenerated);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> BumpAsync(TenantTransaction scope, Guid tenant, Guid id, CancellationToken ct)
    {
        await using var command = Command(scope,
            "UPDATE email_templates SET revision=revision+1 WHERE tenant_id=@tenant AND id=@id RETURNING revision", tenant, id);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task SetCurrentAsync(TenantTransaction scope, Guid tenant, Guid id, int number, CancellationToken ct)
    {
        await using var command = Command(scope,
            "UPDATE email_templates SET current_version=@number,revision=revision+1 WHERE tenant_id=@tenant AND id=@id", tenant, id);
        command.Parameters.AddWithValue("number", number);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<TemplateResult> CommitAsync(TenantTransaction scope, Guid tenant, Guid id, CancellationToken ct)
    {
        var template = await ReadAsync(scope, tenant, id, ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, template);
    }

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, Guid tenant, Guid? id = null)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        if (id is { } value) command.Parameters.AddWithValue("id", value);
        return command;
    }

    private static async Task AuditAsync(TenantTransaction scope, MembershipActor actor, Guid id, int? number, string action,
        CancellationToken ct)
    {
        await using var command = Command(scope, """
            INSERT INTO email_template_audit(id,tenant_id,template_id,version_number,actor_administrator_id,action)
            VALUES (@event,@tenant,@id,@number,@actor,@action)
            """, actor.TenantId, id);
        command.Parameters.AddWithValue("event", Guid.NewGuid());
        command.Parameters.AddWithValue("number", NpgsqlDbType.Integer, (object?)number ?? DBNull.Value);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("action", action);
        await command.ExecuteNonQueryAsync(ct);
    }
}
