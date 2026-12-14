# Postfix acceptance laboratory

Run only on an isolated disposable Linux runner with Docker, sudo, OpenSSL, ca-certificates, python3-dkim and .NET 11. Build the solution in Release first, then:

```sh
bash tools/smtp/run-postfix-lab.sh
```

The lab builds a real Postfix package into a disposable Ubuntu container, creates an internal bridge (172.30.234.0/24), installs an ephemeral trusted IP certificate on the runner, and uses no published SMTP port. A subnet conflict aborts setup. Two virtual Maildir recipients, first@lab.test and second@lab.test, are the only allowed delivery destinations. Other transports fail closed. No external messages or real credentials.

The script tests mandatory TLS, rejects nonlocal/unknown recipients, sends synthetic DKIM-signed MIME with the actual MailKit transport and verifies both delivered Maildir copies and tamper controls independently. A positive SMTP response is not enough: missing delivery fails the lab. Cleanup removes container, network, image, trust entry and temporary files. Do not run on production/shared systems. No production relay configuration is supplied here; production authentication, egress, DSN, monitoring and deployment acceptance remain separate.

See ADR 0055.

## Hosted pipeline (#93)

The same lab then clears only its synthetic Maildirs and runs the actual enabled application worker against an isolated PostgreSQL schema. Restricted send-authorization/enqueue/worker/signing roles, real protected DKIM key, current proof seeded by the test owner. Require accepted state and one attempt, terminal revoked-key and suppressed-recipient failures, unchanged state after restart and duplicate enqueue returning original ID. Verify exactly one delivered copy per mailbox, signed headers/body and independent DKIM using public fixture. Requires PostgreSQL test service as configured by backend CI. No public API, real DNS or production runtime acceptance.

## Real deferred queue snapshot (#104)

After delivery tests, recreate disposable relay with local retry transport (4.2.0), repeat TLS/no-open-relay probes, submit one synthetic DSN-enabled envelope, capture actual postcat and defer records from the isolated queue, require parser/evidence/attestation acceptance in CI. Matching DSN MIME is synthetic; no production collector or permanent-bounce capture. See ADR 0070.

CI correction (#104): keep the normal virtual mailbox transport and apply the deterministic retry transport only via an exact first@lab.test transport map. The original unknown/nonlocal recipient refusal checks are unchanged; no domain-wide retry override.

Second CI correction (#104, ADR 0073): exact recipient map now points to a loopback-only SMTP failure sink. It rejects during delivery with 450 4.2.0, never accepts DATA. Keep both positive and negative RCPT controls. Modern structured bounce/defer format explicitly enabled (legacy compatibility disabled only in this lab).

Third CI correction (#104): CI 48190949349 passed the normal and deferred instance TLS/recipient probes but the internal sink probe subprocess failed without surfacing stderr. Install full python3 rather than python3-minimal; required smtplib/socketserver imports and actual protocol are tested on host and during image build using an ephemeral loopback port. Require bounded readiness before starting Postfix; probe verifies 450 4.2.0, unrelated sender/recipient denial and DATA refusal. Capture retains safe probe diagnostics. No change to production code or existing recipient checks. See ADR 0074.

CI correction (#104, ADR 0075): actual deferred capture succeeded; parser now follows native unspaced name=value writer, requires exact original recipient or explicit exact DSN ORCPT with unchanged envelope pair, rejects contradictory fields. No heuristic or legacy-text fallback. Await dedicated acceptance in CI.

## Actual permanent failure DSN (#106)

After green deferred snapshot acceptance, switch only the controlled loopback sink to 550 5.1.1 and schedule the same original queue ID. Verify relay-owned permanent outcome and locally generated DSN, exact original ENVID/recipient/action/status and production parser/attestation. No retained bounce spool file or production provenance claim. See ADR 0076.

CI correction (#106, ADR 0077): actual permanent DSN reached independent verification, which rejected the Original-Recipient field. Postfix preserves supplied ORCPT, including absence of a space after the semicolon. Accept precisely both native forms with exact recipient and single field; verify the generated notification's local virtual delivery log as well. Standalone negative self-tests added. Full acceptance still pending.

CI correction (#106, ADR 0078): independent real permanent DSN verification passed, strict .NET MIME extraction still failed. Postfix may label ASCII reports with outer 8bit; support that bounded identity encoding while retaining ASCII wire and seven-bit machine checks. Log only safe structural categories in the lab to distinguish other format issues. Await full CI.

Update (#111, ADR 0083): actual independently verified lab permanent DSN traverses persistent spool and standalone collector to real authenticated socket; hold stub persistence before ack to assert retention, then verify scoped hard outcome and applied-only removal. No production capture or PostgreSQL end-to-end claim.

Update (#112, ADR 0084): separate actual lab DSN scenario uses standalone collector and hosted restricted PostgreSQL intake, scoped hard promotion, replay and suppression/tenant checks. Test-owner bridge binds the independent lab token to an isolated fenced outbox row; not original database-to-SMTP linkage or production capture.

Update (#113, ADR 0085): separate native fenced ENVID scenario uses actual MailKit DSN submission on a fresh isolated relay, exact independent token/queue snapshot binding, real hard DSN through standalone collector to PostgreSQL without rewriting feedback_token. Test-owned signature and exclusive lab queue, not production capture or current-key signer acceptance.

Acceptance (#148, ADR 0120): the existing isolated real Postfix hosted-dispatch lab now submits its successful message through the actual role-validated HTTPS public API, asserts pending status, runs the hosted fenced DKIM/SMTP dispatch, then verifies accepted_by_transport and an exact idempotent public replay after restart. Existing stale/suppressed message assertions and independent captured-wire signature verification remain. No production SMTP or deployment.

Acceptance (#153, ADR 0125): the isolated real native mixed-recipient Postfix lab additionally publishes the actual captured hard DSN through the `publish-capture` executable and launches `run-inbox` against the previously retained native ledger. Authenticated Unix socket intake verifies exact packet and single hard recipient; before acknowledgement package is staged and packet retained, afterwards applied receipt persists. A new capture ID for the same wire after restart is deduplicated against that receipt. Existing legacy collector path remains tested separately. Synthetic isolated custody only; no production acquisition.

## Authenticated outbound relay security probe (#162)

Before enabling dispatch on a separately provisioned authenticated SMTP relay, use `python3 tools/smtp/verify-relay.py /private/relay-probe.json [--ca-file /private/relay-ca.pem]` from an authorized client. The private 0600 JSON file (invoking UID, absolute path, no final symlink) must explicitly contain `host`, `port`, `tls` (`starttls` or `implicit`), `username`, `password`, `sender`, `recipient`, and `confirm_controlled_envelope: true`. Use only a controlled synthetic sender/recipient known to be allowed after authentication; never use production customer data. Verified TLS 1.2+, STARTTLS pre-TLS MAIL denial (530), post-TLS anonymous rejection and authenticated acceptance of the same envelope are required. No DATA, message content or delivery. RSET clears the transaction. Implicit TLS does not attempt plaintext. The output contains aggregate booleans only. This is a point-in-time negative control for the selected relay and envelope, not proof against all open-relay configurations, egress or policy bypass. Protect configuration and server logs; no credentials on command line.

## Dedicated authenticated submission reference (#167)

`deploy/postfix/submission-main.cf` is a narrow **reference policy**, not a complete Postfix installation. Use a separate instance with a single submission listener (`submission inet n - n - - smtpd`), preserve required non-listening Postfix services, and independently provision a private Dovecot SASL socket, exact sender-login map (including the controlled DSN envelope sender), trusted certificates, upstream credential map and authenticated upstream submission on port 587. Restrict access to the intended application and egress to the configured upstream; no public SMTP, local mailboxes, or automatic relay provisioning. Protect private files and do not copy credentials into source. The upstream must support the required DSN behavior; retain independent native outcome provenance before staging reports.

For an offline **reference comparison**, save explicitly reviewed parameter snapshot, master service list (`postconf -M`) and override list (`postconf -P`) to separate 0600 files owned by the operator. Run `python3 tools/smtp/check-submission-policy.py /private/main.txt /private/master.txt /private/overrides.txt`. The checker accepts only the exact reference parameter set (except two explicit DNS names), one submission inet listener and no service overrides. A real `postconf -n` normally contains additional distribution settings: review them separately rather than dropping unknown settings and claiming full validation. No inspection of defaults, maps, live listeners, SASL, certs or actual egress; the comparison is not proof of effective policy. Run `postfix check`, review the complete installed configuration and use the authenticated relay probe before enabling dispatch. This reference intentionally does not implement production raw capture or delivery acceptance.
