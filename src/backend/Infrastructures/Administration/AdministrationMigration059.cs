namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration059
{
    internal const string Sql = """
        -- Template test messages (011-FR-014). Only the sender restriction of the template applies: there is no key.
        -- tenant, actor, version, sender, address, idempotency, fingerprint, recipient, subject, text, html, template,
        -- template version, revision of that version, request fingerprint.
        -- status: as rystem_admin_outbox_test_enqueue, then 10 sender not permitted, 11 version not usable,
        -- 12 version changed since it was rendered, 13 request identifier used for another test, 14 not found.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_outbox_template_test_enqueue(uuid, uuid, bigint, uuid, text,
            text, bytea, text, text, text, text, uuid, integer, bigint, bytea)
            RETURNS TABLE (status integer, message_id uuid, retry_seconds integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE prior record; template record; accepted record;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3)
                    THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                IF $6 IS NULL OR $12 IS NULL OR $13 IS NULL OR $14 IS NULL OR $15 IS NULL OR octet_length($15) <> 32
                    OR $11 IS NOT NULL AND (octet_length($11) NOT BETWEEN 1 AND 32768 OR strpos($11, chr(13)) > 0)
                    THEN RETURN QUERY SELECT 9, NULL::uuid, NULL::integer; RETURN; END IF;
                -- The same tenant lock as template changes and acceptance, so nothing changes under the checks.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                -- A repeated request is answered before anything else is checked or counted.
                SELECT e.id, e.request_fingerprint INTO prior FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = $1 AND e.key_id IS NULL AND e.idempotency_key = $6 COLLATE "C";
                IF FOUND THEN
                    IF prior.request_fingerprint = $15
                        THEN RETURN QUERY SELECT 0, prior.id, NULL::integer;
                        ELSE RETURN QUERY SELECT 13, NULL::uuid, NULL::integer;
                    END IF;
                    RETURN;
                END IF;
                SELECT t.archived, t.all_senders, v.state, v.revision INTO template
                    FROM __SCHEMA__.email_templates t JOIN __SCHEMA__.email_template_versions v
                        ON v.tenant_id = t.tenant_id AND v.template_id = t.id AND v.number = $13
                    WHERE t.tenant_id = $1 AND t.id = $12;
                IF NOT FOUND THEN RETURN QUERY SELECT 14, NULL::uuid, NULL::integer; RETURN; END IF;
                IF template.archived OR template.state NOT IN ('draft', 'published')
                    THEN RETURN QUERY SELECT 11, NULL::uuid, NULL::integer; RETURN; END IF;
                IF template.revision <> $14 THEN RETURN QUERY SELECT 12, NULL::uuid, NULL::integer; RETURN; END IF;
                IF NOT template.all_senders AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_template_senders s
                        WHERE s.tenant_id = $1 AND s.template_id = $12 AND s.sender_id = $4)
                    THEN RETURN QUERY SELECT 10, NULL::uuid, NULL::integer; RETURN; END IF;
                SELECT x.status AS outcome, x.message_id AS id, x.retry_seconds AS retry INTO accepted
                    FROM __SCHEMA__.rystem_admin_outbox_test_enqueue($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) x;
                IF accepted.outcome = 0 THEN
                    UPDATE __SCHEMA__.email_outbox SET html_body = $11,
                            fingerprint_version = CASE WHEN $11 IS NULL THEN 1 ELSE 2 END,
                            request_fingerprint = $15, template_id = $12, template_version = $13, template_locale = ''
                        WHERE tenant_id = $1 AND id = accepted.id;
                END IF;
                RETURN QUERY SELECT accepted.outcome, accepted.id, accepted.retry;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_outbox_template_test_enqueue(uuid, uuid, bigint, uuid, text, text, bytea, text, text, text, text, uuid, integer, bigint, bytea) FROM PUBLIC;
        """;
}
