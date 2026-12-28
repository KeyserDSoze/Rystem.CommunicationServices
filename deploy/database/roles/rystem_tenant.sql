-- ConnectionStrings:PostgresTenant: tenant administration under row-level security.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_tenant;
GRANT SELECT, UPDATE(name) ON rystem.tenants TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(enabled, version) ON rystem.administrators TO rystem_tenant;
GRANT SELECT, DELETE ON rystem.admin_sessions TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.administrator_audit, rystem.organization_audit TO rystem_tenant;

-- Services (feature 014): added, renamed, archived and restored, never removed. Triggers keep the first one and keep
-- every row in its own service.
GRANT SELECT, INSERT(tenant_id, id, name), UPDATE(name, archived_at, version) ON rystem.organization_services
    TO rystem_tenant;

GRANT SELECT, INSERT, UPDATE(claimed, verified_until, verification_version, enabled, retired, next_check_at, lease_id, lease_until)
    ON rystem.email_domains TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_domain_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(started_at, attempts) ON rystem.email_domain_query_windows TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(relay_host, spf_include, updated_at) ON rystem.email_dns_domain_settings TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(status, last_check, checked_at, revoked_at, secret_key_id, secret_envelope)
    ON rystem.email_dns_connections TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_dns_consents, rystem.email_dns_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(started_at, calls) ON rystem.email_dns_provider_budget TO rystem_tenant;
GRANT SELECT ON rystem.email_dns_zone_grants, rystem.email_dns_owned_values,
    rystem.email_dns_drift_checks, rystem.email_dns_observations TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_dns_plans TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(state, completed_at) ON rystem.email_dns_operations TO rystem_tenant;

GRANT SELECT(tenant_id, domain_id, id, public_key, created_at, publication_version, publication_verified_until,
        publication_domain_version, lifecycle_state),
    INSERT(tenant_id, domain_id, id, public_key, wrapping_key_id, envelope),
    UPDATE(publication_version, publication_verified_until, publication_domain_version, lifecycle_state)
    ON rystem.email_dkim_keys TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_dkim_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(started_at, attempts) ON rystem.email_dkim_creation_windows TO rystem_tenant;

GRANT SELECT, INSERT(tenant_id, id, domain_id, address, display_name), UPDATE(enabled, version, display_name, profile_version)
    ON rystem.email_senders TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_sender_audit TO rystem_tenant;
GRANT SELECT, INSERT(tenant_id, id, name, service_id), UPDATE(enabled, version) ON rystem.email_sender_groups
    TO rystem_tenant;
GRANT SELECT, INSERT, DELETE ON rystem.email_sender_group_members TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_sender_group_audit TO rystem_tenant;

-- Email templates (feature 011). Triggers keep published versions immutable.
GRANT SELECT, INSERT(tenant_id, id, name, service_id), UPDATE(current_version, all_senders, all_keys, archived, revision)
    ON rystem.email_templates TO rystem_tenant;
GRANT SELECT, INSERT(tenant_id, template_id, number, revision, sample_variables),
    UPDATE(state, revision, sample_variables, published_at, published_by), DELETE ON rystem.email_template_versions TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(subject, html_body, text_body, text_generated), DELETE
    ON rystem.email_template_contents TO rystem_tenant;
GRANT SELECT, INSERT, DELETE ON rystem.email_template_senders, rystem.email_template_keys TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_template_audit TO rystem_tenant;

GRANT SELECT(tenant_id, id, name, created_at, expires_at, revoked_at, replaced_by, service_id) ON rystem.email_api_keys
    TO rystem_tenant;
GRANT SELECT ON rystem.email_api_key_grants, rystem.email_api_key_audit TO rystem_tenant;

GRANT EXECUTE ON FUNCTION
    rystem.rystem_dns_reserve_manual(),
    rystem.rystem_readiness(uuid, uuid, bigint),
    rystem.rystem_transport_read(uuid, uuid, bigint),
    rystem.rystem_transport_save(uuid, uuid, bigint, smallint, text, integer, smallint, text, bytea, text, smallint, integer, bigint),
    rystem.rystem_transport_secret(uuid, uuid, bigint),
    rystem.rystem_transport_selection(uuid),
    rystem.rystem_transport_test_reserve(uuid, uuid, bigint),
    rystem.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid, timestamptz, timestamptz, uuid, integer, uuid),
    rystem.rystem_admin_message_events(uuid, uuid, bigint, uuid),
    rystem.rystem_admin_test_sender(uuid, uuid, bigint, uuid),
    rystem.rystem_admin_sending_view(uuid, uuid, bigint),
    rystem.rystem_admin_outbox_test_enqueue(uuid, uuid, bigint, uuid, text, text, bytea, text, text, text),
    rystem.rystem_admin_outbox_test_replay(uuid, uuid, bigint, text, bytea),
    rystem.rystem_admin_content_refused(uuid, uuid, bigint),
    rystem.rystem_admin_content_precheck(uuid, uuid, bigint, uuid, integer),
    rystem.rystem_transport_direct_dns(uuid, uuid, bigint),
    rystem.rystem_transport_readiness(uuid, uuid, bigint),
    rystem.rystem_transport_readiness_save(uuid, uuid, bigint, uuid, text[]),
    rystem.rystem_admin_outbox_template_test_enqueue(uuid, uuid, bigint, uuid, text, text, bytea, text, text, text, text, uuid, integer, bigint, bytea),
    rystem.rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[]),
    rystem.rystem_api_key_revoke(uuid,uuid,bigint,uuid),
    rystem.rystem_api_key_rotate(uuid,uuid,bigint,uuid,uuid,bytea,integer),
    rystem.rystem_api_key_suppression_add(uuid,uuid,bigint,text),
    rystem.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer),
    rystem.rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text),
    rystem.rystem_api_key_bounce_hold_status(uuid,uuid,bigint),
    rystem.rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid)
TO rystem_tenant;

-- Mailboxes (feature 008): the directory. Message content, folders and the delivery log stay out of reach; the
-- administrator sees counts through rystem_mail_admin_mailbox.
GRANT SELECT, INSERT, UPDATE ON rystem.mail_settings TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(display_name, enabled) ON rystem.mail_principals TO rystem_tenant;
GRANT SELECT, INSERT(tenant_id, id, kind, display_name, owner_principal_id, quota_bytes, quota_messages, service_id),
    UPDATE(display_name, owner_principal_id, enabled, hold, quota_bytes, quota_messages, retention_days, deleted_at)
    ON rystem.mail_mailboxes TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(enabled), DELETE ON rystem.mail_aliases TO rystem_tenant;
GRANT SELECT, INSERT, DELETE ON rystem.mail_alias_targets, rystem.mail_grants TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(mailbox_id, alias_id, previous_mailbox_id, released_at), DELETE
    ON rystem.mail_addresses TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(state, postmaster_mailbox_id, catch_all_mailbox_id, mx_checked_at, version)
    ON rystem.mail_inbound_domains TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.mail_audit TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_mail_admin_mailbox(uuid, uuid) TO rystem_tenant;
-- Which return path the selected relay uses, for the DNS records of sender domains.
GRANT EXECUTE ON FUNCTION rystem.rystem_transport_return_path(uuid, uuid, bigint) TO rystem_tenant;
-- Webhook endpoints and their deliveries (feature 003). The tables stay out of reach; a secret is never read back.
GRANT EXECUTE ON FUNCTION rystem.rystem_webhook_list(uuid, uuid, bigint),
    rystem.rystem_webhook_create(uuid, uuid, bigint, uuid, text, text[], boolean, uuid, text, bytea),
    rystem.rystem_webhook_update(uuid, uuid, bigint, uuid, text, text[], boolean, bigint),
    rystem.rystem_webhook_set_enabled(uuid, uuid, bigint, uuid, boolean, bigint),
    rystem.rystem_webhook_delete(uuid, uuid, bigint, uuid, bigint),
    rystem.rystem_webhook_test(uuid, uuid, bigint, uuid, uuid),
    rystem.rystem_webhook_rotate(uuid, uuid, bigint, uuid, uuid, text, bytea, integer, bigint),
    rystem.rystem_webhook_deliveries(uuid, uuid, bigint, uuid, text, uuid, integer),
    rystem.rystem_webhook_redeliver(uuid, uuid, bigint, uuid, uuid),
    rystem.rystem_webhook_replay(uuid, uuid, bigint, uuid, timestamptz, timestamptz, text[], uuid),
    rystem.rystem_admin_attachment_policy(uuid, uuid, bigint),
    rystem.rystem_admin_attachment_policy_save(uuid, uuid, bigint, bigint, text, integer, bigint, bigint)
    TO rystem_tenant;
-- The organization's unsubscribe list.
GRANT EXECUTE ON FUNCTION rystem.rystem_unsubscribe_list(uuid, uuid, bigint, text, text, integer),
    rystem.rystem_unsubscribe_remove(uuid, uuid, bigint, text, text) TO rystem_tenant;
-- A notice to a mail user about their app passwords (OQ-031); no other way into a mailbox.
GRANT EXECUTE ON FUNCTION rystem.rystem_mail_notice_prepare(uuid, uuid, uuid),
    rystem.rystem_mail_notice_deliver(uuid, uuid, uuid, bigint, text, bytea, jsonb) TO rystem_tenant;
-- App passwords (009): issued and revoked here; the salt and digest are never read back.
GRANT SELECT(tenant_id, id, principal_id, name, scopes, created_at, expires_at, revoked_at, last_used_at, last_used_protocol),
    INSERT, UPDATE(revoked_at) ON rystem.mail_app_passwords TO rystem_tenant;
-- Identity providers and linked identities of mail users (009), and the one-time codes for their settings page. A
-- code's digest is never read back; sessions stay out of reach.
GRANT SELECT, INSERT, UPDATE(name, client_id, audiences, required_scope, algorithms, link_by_email, enabled), DELETE
    ON rystem.mail_identity_providers TO rystem_tenant;
GRANT SELECT, INSERT, DELETE ON rystem.mail_identity_links TO rystem_tenant;
GRANT SELECT(tenant_id, id, principal_id, created_by, created_at, expires_at, used_at, revoked_at), INSERT, UPDATE(revoked_at)
    ON rystem.mail_user_invitations TO rystem_tenant;

-- The organization's own subscription and usage (feature 013), read only. Triggers write them.
GRANT SELECT ON rystem.marketplace_subscriptions, rystem.marketplace_usage, rystem.marketplace_usage_batches TO rystem_tenant;
