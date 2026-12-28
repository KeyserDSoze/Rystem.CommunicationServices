using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public static class RuntimeDatabaseGuard
{
    public static async Task<(string Role, string Database, string Schema)> IdentityAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT current_user::text, current_database(), current_schema()", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Database identity unavailable.");
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    public static async Task ValidateAsync(NpgsqlDataSource runtime, TenantDatabase tenant, CancellationToken ct = default)
    {
        if (!tenant.IsDedicated) throw new InvalidOperationException("PostgresTenant is required outside development and testing.");
        await tenant.ValidateAsync(ct);
        await using var connection = await runtime.OpenConnectionAsync(ct);
        var auth = await IdentityAsync(connection, ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (auth.Role == scoped.Role || auth.Database != scoped.Database || auth.Schema != scoped.Schema)
            throw new InvalidOperationException("Runtime and tenant roles must be distinct and use the same database/schema.");
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb)
                AND NOT has_schema_privilege(current_user, current_schema(), 'CREATE')
                AND (
                    SELECT count(*) = 117 AND COALESCE(bool_and(
                        NOT pg_has_role(current_user, c.relowner, 'MEMBER')
                        AND NOT has_table_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                        AND NOT has_any_column_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')), false)
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema()
                        AND c.relname IN ('tenants','administrators','admin_sessions','administrator_audit',
                            'organization_audit','admin_attempt_windows','rystem_schema_migrations','email_domains','email_domain_audit','email_domain_query_windows','email_dns_global_budget','email_dkim_keys','email_dkim_audit','email_dkim_creation_windows','email_senders','email_sender_audit','email_sender_groups','email_sender_group_members','email_sender_group_audit','email_api_keys','email_api_key_grants','email_api_key_audit','email_api_key_auth_budget','email_send_tenant_budget','email_send_key_budget','email_api_key_ingress_budget','email_outbox','email_recipient_suppressions','email_recipient_bounces','email_bounce_holds','email_suppression_release_audit','email_bounce_overflow','email_bounce_hold_audit','admin_devices','admin_mfa','admin_recovery_codes','email_transport_policies','email_transport_configurations','email_platform_relay','email_transport_audit','email_transport_test_windows','email_outbox_deliveries','email_outbox_recipients','email_dns_domain_settings','email_dns_connections','email_dns_consents','email_dns_audit','email_dns_provider_budget','email_dns_zone_grants','email_dns_plans','email_dns_operations','email_dns_owned_values','email_dns_drift_checks','email_dns_observations','email_templates','email_template_versions','email_template_contents','email_template_senders','email_template_keys','email_template_audit','email_direct_settings','email_direct_addresses','email_delivery_nodes','email_delivery_preflights','email_direct_attempts','email_direct_cooldowns','email_sender_readiness','mail_settings','mail_principals','mail_mailboxes','mail_aliases','mail_alias_targets','mail_addresses','mail_grants','mail_inbound_domains','mail_audit','mail_folders','mail_content','mail_entries','mail_search_text','mail_tombstones','mail_inbound_log','mail_inbound_rate','mail_app_passwords','mail_auth_failures','mail_auth_sources','mail_identity_providers','mail_identity_links','mail_user_invitations','mail_user_sessions','mail_oidc_attempts','mail_identity_unlinked','email_unsubscribe_settings','email_unsubscribe_tokens','email_unsubscribes','email_events','email_event_sequences','marketplace_subscriptions','marketplace_events','marketplace_usage','marketplace_usage_batches','organization_services','email_sending_settings','email_sending_controls','email_sending_usage','email_sending_outcomes','email_sending_events','email_complaints','email_content_counts','email_webhook_endpoints','email_webhook_deliveries','email_webhook_attempts','email_webhook_limits','email_attachment_policies','email_attachment_policy_audit','email_uploads','email_outbox_attachments')
                )
                AND (
                    SELECT count(*) = 48 AND COALESCE(bool_and(p.prosecdef
                        AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN (
                        'rystem_schema_version','rystem_find_bootstrap','rystem_find_username','rystem_find_administrator',
                        'rystem_replace_password','rystem_reserve_attempt','rystem_create_session','rystem_find_session',
                        'rystem_revoke_session','rystem_provision','rystem_list_organizations','rystem_set_organization_active',
                        'rystem_find_device','rystem_remember_device','rystem_reset_password','rystem_mfa_read','rystem_mfa_start',
                        'rystem_mfa_confirm','rystem_mfa_use_step','rystem_mfa_use_recovery','rystem_mfa_failed','rystem_mfa_recovery_codes',
                        'rystem_platform_transport_policy_read','rystem_platform_transport_policy_save','rystem_platform_relay_read',
                        'rystem_platform_relay_save','rystem_platform_relay_secret','rystem_platform_relay_test_reserve',
                        'rystem_platform_dns_grant_list','rystem_platform_dns_grant_create','rystem_platform_dns_grant_revoke',
                        'rystem_platform_direct_read','rystem_platform_direct_settings_save','rystem_platform_direct_enable',
                        'rystem_platform_direct_address_save','rystem_platform_direct_preflight_request',
                        'rystem_platform_direct_pause','rystem_platform_unsubscribe_read','rystem_platform_unsubscribe_save',
                        'rystem_entra_accounts','rystem_platform_marketplace_overview',
                        'rystem_platform_sending_overview','rystem_platform_sending_settings_save',
                        'rystem_platform_sending_limits_save','rystem_platform_sending_pause',
                        'rystem_platform_sending_release','rystem_platform_feedback_read','rystem_platform_feedback_save')
                )
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND (p.proname LIKE 'rystem_dns_%' OR p.proname LIKE 'rystem_dkim_%' OR p.proname LIKE 'rystem_api_key_%' OR p.proname LIKE 'rystem_transport_%' OR p.proname LIKE 'rystem_delivery_%'
                            OR p.proname LIKE 'rystem_admin_%' OR p.proname LIKE 'rystem_outbox_%' OR p.proname LIKE 'rystem_feedback_%'
                            OR p.proname LIKE 'rystem_mail_%' OR p.proname LIKE 'rystem_marketplace_%' OR p.proname LIKE 'rystem_webhook_%' OR p.proname IN ('rystem_suppression_record','rystem_suppression_complaint')
                            OR p.proname IN ('rystem_recover_administrator','rystem_readiness'))
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Postgres must use the restricted runtime function role, without table grants or ownership.");
        await using var version = new NpgsqlCommand("SELECT rystem_schema_version()", connection);
        if (await version.ExecuteScalarAsync(ct) is not int value || value != PostgresAdministratorStore.SchemaVersion)
            throw new InvalidOperationException("Database schema version is not supported. Run offline initialization.");
    }
}
