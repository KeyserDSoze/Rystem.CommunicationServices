namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration037
{
    internal const string Sql = """
        -- Hard evidence has always prevented release via the scoped function.
        -- Normalize historical metadata without changing revision or audit history.
        UPDATE __SCHEMA__.email_recipient_suppressions
            SET release_allowed=false WHERE source_message_id IS NOT NULL AND release_allowed;
        ALTER TABLE __SCHEMA__.email_recipient_suppressions
            ADD CONSTRAINT suppression_hard_not_releasable CHECK (source_message_id IS NULL OR NOT release_allowed);

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_bounce_record(uuid,uuid,text,integer)
        RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_outbox%ROWTYPE; position integer; previous integer; folded text;
        BEGIN
            IF $1 IS NULL OR $2 IS NULL OR $3 IS NULL OR octet_length($3) NOT BETWEEN 3 AND 254
                OR $4 IS NULL OR $4 NOT IN (1,2) THEN RETURN 0; END IF;
            -- Feedback remains valid after key revocation or tenant suspension.
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=$1 AND e.id=$2
                AND e.state IN ('sent','uncertain') FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT v.ordinality::integer INTO position FROM unnest(item.recipients) WITH ORDINALITY AS v(address,ordinality)
                WHERE v.address COLLATE "C"=$3 COLLATE "C";
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT b.kind INTO previous FROM __SCHEMA__.email_recipient_bounces b
                WHERE b.tenant_id=$1 AND b.message_id=$2 AND b.recipient_index=position;
            IF FOUND AND previous >= $4 THEN RETURN 2; END IF;
            INSERT INTO __SCHEMA__.email_recipient_bounces(tenant_id,message_id,recipient_index,kind)
                VALUES ($1,$2,position,$4) ON CONFLICT (tenant_id,message_id,recipient_index)
                DO UPDATE SET kind=EXCLUDED.kind,recorded_at=clock_timestamp();
            IF $4=2 THEN
                folded:=lower($3 COLLATE "C");
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1 AND s.address=folded COLLATE "C") THEN
                    IF (SELECT count(*) FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1)>=10000 THEN
                        INSERT INTO __SCHEMA__.email_bounce_holds(tenant_id) VALUES ($1) ON CONFLICT DO NOTHING;
                        IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1 AND v.address=folded COLLATE "C") THEN
                            IF (SELECT count(*) FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1)>=10000 THEN
                                UPDATE __SCHEMA__.email_bounce_holds h SET evidence_complete=false WHERE h.tenant_id=$1;
                            ELSE
                                INSERT INTO __SCHEMA__.email_bounce_overflow(tenant_id,address,source_message_id)
                                    VALUES ($1,folded,$2);
                            END IF;
                        END IF;
                        RETURN 3;
                    END IF;
                    INSERT INTO __SCHEMA__.email_recipient_suppressions(tenant_id,address,source_message_id,release_allowed)
                        VALUES ($1,folded,$2,false);
                ELSE
                    -- Preserve original manual actor/time, but hard evidence permanently prevents release.
                    UPDATE __SCHEMA__.email_recipient_suppressions s SET source_message_id=$2,
                        release_allowed=false,revision=gen_random_uuid()
                        WHERE s.tenant_id=$1 AND s.address=folded COLLATE "C" AND s.source_message_id IS NULL;
                END IF;
            END IF;
            RETURN 1;
        END
        $function$;
        """;
}
