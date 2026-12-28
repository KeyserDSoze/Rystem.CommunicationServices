using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

/// <summary>Tenant-scoped operations use a transaction-local context, never a pooled session setting.</summary>
public sealed class TenantDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly bool ownsSource;

    public TenantDatabase(NpgsqlDataSource fallback, string? scopedConnection)
    {
        ownsSource = !string.IsNullOrWhiteSpace(scopedConnection);
        source = ownsSource ? NpgsqlDataSource.Create(scopedConnection!) : fallback;
    }

    private TenantDatabase(NpgsqlDataSource dedicated)
    {
        source = dedicated ?? throw new ArgumentNullException(nameof(dedicated));
        ownsSource = true;
    }

    /// <summary>Transfers ownership of a dedicated tenant pool to this instance.</summary>
    public static TenantDatabase FromDedicatedSource(NpgsqlDataSource dedicated) => new(dedicated);

    public bool IsDedicated => ownsSource;

    public async Task<(string Role, string Database, string Schema)> IdentityAsync(CancellationToken ct = default)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        return await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
    }

    public async Task ValidateAsync(CancellationToken ct = default)
    {
        if (!ownsSource) return; // Transitional single-role setup, not a production security boundary.
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb)
                AND (
                    SELECT count(*) = 53 AND COALESCE(bool_and(c.relrowsecurity
                        AND NOT pg_has_role(current_user, c.relowner, 'MEMBER')), false)
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema()
                        AND c.relname IN ('tenants', 'administrators', 'admin_sessions', 'administrator_audit', 'organization_audit', 'email_domains', 'email_domain_audit', 'email_domain_query_windows', 'email_dkim_keys', 'email_dkim_audit', 'email_dkim_creation_windows', 'email_senders', 'email_sender_audit', 'email_sender_groups', 'email_sender_group_members', 'email_sender_group_audit', 'email_api_keys', 'email_api_key_grants', 'email_api_key_audit', 'email_dns_domain_settings', 'email_dns_connections', 'email_dns_consents', 'email_dns_audit', 'email_dns_provider_budget', 'email_dns_zone_grants', 'email_dns_plans', 'email_dns_operations', 'email_dns_owned_values', 'email_dns_drift_checks', 'email_dns_observations', 'email_templates', 'email_template_versions', 'email_template_contents', 'email_template_senders', 'email_template_keys', 'email_template_audit', 'mail_settings', 'mail_principals', 'mail_mailboxes', 'mail_aliases', 'mail_alias_targets', 'mail_addresses', 'mail_grants', 'mail_inbound_domains', 'mail_audit', 'mail_app_passwords', 'mail_identity_providers', 'mail_identity_links', 'mail_user_invitations', 'marketplace_subscriptions', 'marketplace_usage', 'marketplace_usage_batches', 'organization_services')
                )
                AND NOT has_column_privilege(current_user,'tenants','active','UPDATE')
                AND NOT has_column_privilege(current_user,'tenants','lifecycle_version','UPDATE')
                AND NOT has_column_privilege(current_user,'email_domains','authorization_version','UPDATE')
                AND NOT has_column_privilege(current_user,'email_domains','dkim_proof_floor','UPDATE')
                AND NOT has_schema_privilege(current_user, current_schema(), 'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname LIKE 'rystem_%' AND p.proname NOT IN ('rystem_dns_reserve_manual','rystem_admin_message_events','rystem_api_key_issue','rystem_api_key_revoke','rystem_api_key_rotate','rystem_api_key_suppression_add','rystem_api_key_suppression_list','rystem_api_key_suppression_release','rystem_api_key_bounce_hold_status','rystem_api_key_bounce_hold_reconcile','rystem_readiness','rystem_transport_read','rystem_transport_save','rystem_transport_secret','rystem_transport_selection','rystem_transport_test_reserve','rystem_admin_message_list','rystem_admin_test_sender','rystem_admin_outbox_test_enqueue','rystem_admin_outbox_template_test_enqueue','rystem_transport_direct_dns','rystem_transport_readiness','rystem_transport_readiness_save','rystem_mail_admin_mailbox','rystem_mail_notice_prepare','rystem_mail_notice_deliver','rystem_transport_return_path','rystem_unsubscribe_list','rystem_unsubscribe_remove','rystem_admin_sending_view','rystem_admin_outbox_test_replay','rystem_admin_content_refused','rystem_admin_content_precheck','rystem_webhook_list','rystem_webhook_create','rystem_webhook_update','rystem_webhook_set_enabled','rystem_webhook_delete','rystem_webhook_test','rystem_webhook_rotate','rystem_webhook_deliveries','rystem_webhook_redeliver','rystem_webhook_replay','rystem_admin_attachment_policy','rystem_admin_attachment_policy_save')
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(p.prosecdef AND p.pronargs = 0
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname = 'rystem_dns_reserve_manual')
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(p.prosecdef AND p.pronargs = 3
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname = 'rystem_readiness')
                AND (SELECT count(*) = 8 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_transport_read','rystem_transport_save','rystem_transport_secret','rystem_transport_selection','rystem_transport_test_reserve','rystem_transport_direct_dns','rystem_transport_readiness','rystem_transport_readiness_save'))
                AND (SELECT count(*) = 11 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')
                    AND ((p.proname='rystem_admin_sending_view' AND p.pronargs=3)
                        OR (p.proname='rystem_admin_message_list' AND p.pronargs=11)
                        OR (p.proname='rystem_admin_message_events' AND p.pronargs=4)
                        OR (p.proname='rystem_admin_test_sender' AND p.pronargs=4)
                        OR (p.proname='rystem_admin_outbox_test_enqueue' AND p.pronargs=10)
                        OR (p.proname='rystem_admin_outbox_template_test_enqueue' AND p.pronargs=15)
                        OR (p.proname='rystem_admin_outbox_test_replay' AND p.pronargs=5)
                        OR (p.proname='rystem_admin_content_refused' AND p.pronargs=3)
                        OR (p.proname='rystem_admin_content_precheck' AND p.pronargs=5)
                        OR (p.proname='rystem_admin_attachment_policy' AND p.pronargs=3)
                        OR (p.proname='rystem_admin_attachment_policy_save' AND p.pronargs=8))), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_admin_message_list','rystem_admin_message_events','rystem_admin_test_sender','rystem_admin_outbox_test_enqueue','rystem_admin_outbox_template_test_enqueue','rystem_admin_sending_view','rystem_admin_outbox_test_replay','rystem_admin_content_refused','rystem_admin_content_precheck','rystem_admin_attachment_policy','rystem_admin_attachment_policy_save'))
                AND (SELECT count(*) = 60 AND COALESCE(bool_and(
                    NOT pg_has_role(current_user, c.relowner, 'MEMBER')
                    AND NOT has_table_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                    AND NOT has_any_column_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')), false)
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema() AND c.relname IN ('email_dns_global_budget','email_api_key_auth_budget','email_send_tenant_budget','email_send_key_budget','email_api_key_ingress_budget','email_outbox','email_recipient_suppressions','email_recipient_bounces','email_bounce_holds','email_suppression_release_audit','email_bounce_overflow','email_bounce_hold_audit','admin_devices','admin_mfa','admin_recovery_codes','email_transport_policies','email_transport_configurations','email_platform_relay','email_transport_audit','email_transport_test_windows','email_outbox_deliveries','email_outbox_recipients','email_direct_settings','email_direct_addresses','email_delivery_nodes','email_delivery_preflights','email_direct_attempts','email_direct_cooldowns','email_sender_readiness','mail_folders','mail_content','mail_entries','mail_search_text','mail_tombstones','mail_inbound_log','mail_inbound_rate','mail_auth_failures','mail_auth_sources','mail_user_sessions','mail_oidc_attempts','email_unsubscribe_settings','email_unsubscribe_tokens','email_unsubscribes','email_events','email_event_sequences','email_sending_settings','email_sending_controls','email_sending_usage','email_sending_outcomes','email_sending_events','email_complaints','email_content_counts','email_webhook_endpoints','email_webhook_deliveries','email_webhook_attempts','email_webhook_limits','email_attachment_policies','email_attachment_policy_audit','email_uploads','email_outbox_attachments'))
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'envelope', 'SELECT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'wrapping_key_id', 'SELECT')
                AND NOT has_table_privilege(current_user, 'email_dkim_keys', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_table_privilege(current_user, 'email_dkim_keys', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'publication_version', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'publication_verified_until', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'publication_domain_version', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'lifecycle_state', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'refresh_next_at', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'refresh_lease_until', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_dkim_keys', 'refresh_domain_version', 'INSERT')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_dkim_keys'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('publication_version','publication_verified_until','publication_domain_version','lifecycle_state')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_senders', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_table_privilege(current_user, 'email_senders', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_senders', 'enabled', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_senders', 'version', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_senders', 'profile_version', 'INSERT')
                -- A role that manages senders also needs the schema 40 columns, so a missed regrant fails at startup.
                AND (NOT has_column_privilege(current_user, 'email_senders', 'address', 'INSERT')
                    OR has_column_privilege(current_user, 'email_senders', 'display_name', 'INSERT'))
                AND (NOT has_column_privilege(current_user, 'email_senders', 'enabled', 'UPDATE')
                    OR (has_column_privilege(current_user, 'email_senders', 'display_name', 'UPDATE')
                        AND has_column_privilege(current_user, 'email_senders', 'profile_version', 'UPDATE')))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_senders'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('enabled','version','display_name','profile_version')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_sender_audit', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_sender_audit', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_sender_groups', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND NOT has_column_privilege(current_user, 'email_sender_groups', 'enabled', 'INSERT')
                AND NOT has_column_privilege(current_user, 'email_sender_groups', 'version', 'INSERT')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_sender_groups'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('enabled','version')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_sender_group_members', 'UPDATE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_sender_group_members', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_sender_group_audit', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_sender_group_audit', 'UPDATE')
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(p.prosecdef AND p.pronargs = 9
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname='rystem_api_key_issue')
                AND (SELECT count(*) = 2 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND ((p.proname='rystem_api_key_revoke' AND p.pronargs=4) OR (p.proname='rystem_api_key_rotate' AND p.pronargs=7))),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname IN ('rystem_api_key_revoke','rystem_api_key_rotate'))
                AND NOT has_table_privilege(current_user, 'email_dns_domain_settings', 'DELETE,TRUNCATE')
                AND NOT has_column_privilege(current_user, 'email_dns_domain_settings', 'tenant_id', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'email_dns_domain_settings', 'domain_id', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_connections', 'UPDATE,DELETE,TRUNCATE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_dns_connections'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('status','last_check','checked_at','revoked_at','secret_key_id','secret_envelope')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_dns_consents', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_consents', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_audit', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_audit', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_zone_grants', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_zone_grants', 'INSERT,UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_plans', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_plans', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_operations', 'UPDATE,DELETE,TRUNCATE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_dns_operations'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('state','completed_at')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_dns_owned_values', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_owned_values', 'INSERT,UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_drift_checks', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_drift_checks', 'INSERT,UPDATE')
                AND NOT has_table_privilege(current_user, 'email_dns_observations', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_dns_observations', 'INSERT,UPDATE')
                -- Template grants are optional; when present they are no wider than these.
                AND NOT has_table_privilege(current_user, 'email_templates', 'UPDATE,DELETE,TRUNCATE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_templates'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('current_version','all_senders','all_keys','archived','revision')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_template_versions', 'UPDATE,TRUNCATE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_template_versions'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('state','revision','sample_variables','published_at','published_by')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_template_contents', 'TRUNCATE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid = 'email_template_contents'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('subject','html_body','text_body','text_generated')
                        AND has_column_privilege(current_user, a.attrelid, a.attnum, 'UPDATE')
                )
                AND NOT has_table_privilege(current_user, 'email_template_senders', 'UPDATE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_template_senders', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_template_keys', 'UPDATE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_template_keys', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'email_template_audit', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_any_column_privilege(current_user, 'email_template_audit', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'email_api_keys', 'digest', 'SELECT')
                -- A service is added, renamed and archived, never removed, and the first one stays the first.
                AND NOT has_table_privilege(current_user, 'organization_services', 'INSERT,UPDATE,DELETE,TRUNCATE')
                AND NOT has_column_privilege(current_user, 'organization_services', 'tenant_id', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'organization_services', 'id', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'organization_services', 'is_default', 'INSERT')
                AND NOT has_column_privilege(current_user, 'organization_services', 'is_default', 'UPDATE')
                -- What is created in a service needs the schema 72 grants, so a missed regrant fails at startup.
                AND (NOT has_column_privilege(current_user, 'email_sender_groups', 'name', 'INSERT')
                    OR (has_column_privilege(current_user, 'email_sender_groups', 'service_id', 'INSERT')
                        AND has_table_privilege(current_user, 'organization_services', 'SELECT')))
                AND (NOT has_column_privilege(current_user, 'email_api_keys', 'name', 'SELECT')
                    OR has_column_privilege(current_user, 'email_api_keys', 'service_id', 'SELECT'))
                AND (NOT has_column_privilege(current_user, 'email_templates', 'name', 'INSERT')
                    OR has_column_privilege(current_user, 'email_templates', 'service_id', 'INSERT'))
                AND (NOT has_column_privilege(current_user, 'mail_mailboxes', 'kind', 'INSERT')
                    OR has_column_privilege(current_user, 'mail_mailboxes', 'service_id', 'INSERT'))
                -- Mailbox counters and identifiers belong to the store and its triggers; nothing is erased here.
                AND NOT has_table_privilege(current_user, 'mail_mailboxes', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_column_privilege(current_user, 'mail_mailboxes', 'used_bytes', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'mail_mailboxes', 'message_count', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'mail_mailboxes', 'modseq', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'mail_mailboxes', 'used_bytes', 'INSERT')
                AND NOT has_table_privilege(current_user, 'mail_principals', 'DELETE,TRUNCATE')
                -- An app password can be issued and revoked here, never read back.
                AND NOT has_column_privilege(current_user, 'mail_app_passwords', 'digest', 'SELECT')
                AND NOT has_column_privilege(current_user, 'mail_app_passwords', 'salt', 'SELECT')
                AND NOT has_table_privilege(current_user, 'mail_app_passwords', 'DELETE,TRUNCATE')
                AND NOT has_column_privilege(current_user, 'mail_app_passwords', 'digest', 'UPDATE')
                AND NOT has_table_privilege(current_user, 'mail_audit', 'UPDATE,DELETE,TRUNCATE')
                -- A one-time code is issued and revoked here; its digest is never read back.
                AND NOT has_column_privilege(current_user, 'mail_user_invitations', 'digest', 'SELECT')
                AND NOT has_column_privilege(current_user, 'mail_user_invitations', 'digest', 'UPDATE')
                AND NOT has_column_privilege(current_user, 'mail_identity_providers', 'issuer', 'UPDATE')
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(p.prosecdef AND p.pronargs = 2
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname = 'rystem_mail_admin_mailbox')
                AND (SELECT count(*) = 2 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_mail_notice_prepare','rystem_mail_notice_deliver'))
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname = 'rystem_transport_return_path')
                AND (SELECT count(*) = 2 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_unsubscribe_list','rystem_unsubscribe_remove'))
                AND (SELECT count(*) = 10 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_webhook_list','rystem_webhook_create','rystem_webhook_update','rystem_webhook_set_enabled','rystem_webhook_delete','rystem_webhook_test','rystem_webhook_rotate','rystem_webhook_deliveries','rystem_webhook_redeliver','rystem_webhook_replay'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname=current_schema() AND c.relname IN ('email_api_keys','email_api_key_grants','email_api_key_audit')
                    AND (has_table_privilege(current_user,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                        OR has_any_column_privilege(current_user,c.oid,'INSERT,UPDATE,REFERENCES'))
                )
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("PostgresTenant must use a non-owner, non-privileged role and the migrated RLS schema.");
    }

    public async Task<TenantTransaction> OpenAsync(Guid tenantId, CancellationToken ct)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("Tenant scope is required.", nameof(tenantId));
        var connection = await source.OpenConnectionAsync(ct);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            try
            {
                await using var command = new NpgsqlCommand("SELECT set_config('rystem.tenant_id', @tenant, true)", connection, transaction);
                command.Parameters.AddWithValue("tenant", tenantId.ToString("D"));
                await command.ExecuteNonQueryAsync(ct);
                return new TenantTransaction(connection, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => ownsSource ? source.DisposeAsync() : ValueTask.CompletedTask;
}

public sealed class TenantTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public NpgsqlConnection Connection { get; } = connection;
    public NpgsqlTransaction Transaction { get; } = transaction;

    public async ValueTask DisposeAsync()
    {
        try { await Transaction.DisposeAsync(); }
        finally { await Connection.DisposeAsync(); }
    }
}
