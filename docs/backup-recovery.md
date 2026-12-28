# Backup and disaster recovery preparation

## Scope and trust boundary

A recoverable generation must include the PostgreSQL database and required cluster roles/grants, application Data Protection keys and DKIM wrapping secret, restricted configuration, TLS and trust material, collector attestation key, generation ledger, spool, capture inbox, archives and separately managed Postfix state. Do not copy a live PostgreSQL data directory or live queue as a consistent backup. Establish a maintenance fence (stop intake, dispatch, collectors and capture producers; verify no unresolved handoff), take supported PostgreSQL logical/physical backups and coordinate relay/collector custody. Protect independent DNS and certificate configuration. Do not assume a copied spool may be safely replayed after recovery.

Use an independently approved encryption and key-custody process; never place plaintext secrets or backups in the repository. Keep recovery keys separately with access control and tested recovery procedures. For each coordinated generation place six **already encrypted** artifacts, with these exact names, in an otherwise empty 0700 directory owned by the operator:

- database.enc — database backup
- roles.enc — roles and grants, including separately protected credential material if needed
- application-state.enc — application state and Data Protection
- collector-state.enc — ledger, spool, inbox, archives, collector key material
- postfix-state.enc — separately coordinated relay state
- configuration.enc — protected runtime configuration, DKIM wrapping and trust material

Each file must be regular, 0600, single-linked, nonempty, and at most 64 GiB. If a component is unused, document that explicitly inside its encrypted artifact. Use a generation UUID in lowercase N format and keep it in independent custody records.

```sh
python3 tools/backup/manifest.py seal /private/backup-generation <generationN> --confirm-encrypted-custody
python3 tools/backup/manifest.py verify /private/backup-generation <generationN>
```

The manifest is deterministic canonical JSON containing generation, six exact names, logical sizes and SHA-256 values. Publication refuses overwrite; identical retry is a no-op. Independent verification recomputes all hashes, refuses missing, extra, unsafe, altered or partial files and returns aggregate counts only. Stop all writers while sealing/verifying. An interrupted manifest temporary is not auto-recovered. No encryption detection, signing, backup creation, directory fsync/power-loss durability, deletion or restoration is implemented. An attacker controlling artifacts and manifest can recompute hashes. Keep the manifest in independent protected custody; use authenticated encryption and independently verified backup provenance.

## Stored content: mail and attachments

With mailboxes or [attachments](public-email-api.md#attachments), a generation has three parts that only work together:

1. **the database**, which says what each object is and holds its data key, wrapped;
2. **the content store** (the `mail-content` container on Azure, or the folder of `Local` storage);
3. **the content key** (`ContentStorage:Encryption`, the `content-encryption-key` secret on Azure), and every retired key still in use. Keep it apart from the other two: it opens them, and without it nothing stored can be read.

Back up the database first and the content store after it: what was stored in between stays unused, and only what was removed in between is missing (on Azure, deleted blobs stay recoverable for 30 days). Restore in the same order: database, then objects, then start with the same keys. A content store older than the database leaves rows without objects: messages that need them wait as `content_unreadable` or `content_unavailable` until the objects are back or the retry window ends, and are not sent altered. Deleted data stays in database backups, data keys included, until those expire.

The order was rehearsed with synthetic data on the Compose stack (`src/frontend/e2e/restore.spec.ts`): with every writing service stopped, `pg_dump` of the database and then a copy of the `Local` content folder; both destroyed and restored with the same keys; a message with a file, queued before the loss, was then delivered once, with the same bytes and a valid signature. The server and its roles survived: on a new server create the roles first ([database](database-runtime.md)). Azure point-in-time restore, blob recovery and a backup taken while the platform is writing have not been rehearsed (task T113).

## Recovery gate

Restore only into an isolated environment with SMTP/network egress blocked and dispatch/DSN/capture disabled. Verify artifact integrity and decrypt using approved tooling; validate PostgreSQL schema, roles, tenant isolation, DKIM wrapping keys, Data Protection and retained spool/ledger/inbox integrity before any serving process. Reconcile ambiguous handoffs with independent relay evidence; never bulk replay or rewrite tokens. Independently validate DNS, certificates, relay restrictions, readiness and actual controlled end-to-end delivery. Require operator approval before reopening intake or dispatch. Test recovery regularly and record recovery point/time objectives and evidence separately. A verified manifest is not a successful recovery.

## Offline database capability check (#169)

In the isolated restored environment, run the application with the single argument `--verify-restored-database` (container example: append that argument to the application entrypoint). Supply the restricted runtime and tenant connection strings via private environment configuration; no initial password, development defaults or initialization flag. The command checks the existing schema, bootstrap presence and production database role guards even in a testing environment. Optional feature flags select which existing database capability roles are also verified (public API, DNS refresh, retention, dispatch, DSN intake); no HTTP listener, hosted worker, migration, socket binding or SMTP call is started. Aggregate JSON reports schema version and count of checked role capabilities; failure is generic and nonzero. A 60-second cooperative cancellation budget applies to guard operations, with existing provider timeouts also applicable. This is not a data consistency, key decryption, delivery or full restore proof. Test coverage reuses the actual restricted PostgreSQL role fixture; operational process acceptance is still required.

## Offline collector restoration gate (#170)

With all intake, dispatch, collectors and capture producers stopped, run `DsnCollector verify-restored-state <absolute-spool> <absolute-ledger> <absolute-inbox> <controlled-return-path> --confirm-offline`. Existing private structural inventories are checked sequentially under their individual locks (which may be created), not as a global snapshot. Require no outstanding packets, spool uncertainty, ledger temporary/held or legacy bindings, or ready/temporary capture packages. Report only counts of committed receipts, retained evidence, retired generations and staged packages. No keys, network, automatic repair, deletion or replay. Staged packages and receipts are structurally validated, not proof of delivery or cross-store consistency; independently reconcile restored database, external archives, relay evidence and ambiguous handoffs before enabling delivery. The command intentionally refuses even valid pending work until an operator establishes a safe recovery plan.

Standalone acceptance (#171, ADR 0142): CI supplies the actual built application apphost to the existing isolated restricted PostgreSQL role fixture. The process must exit with only the expected aggregate JSON; owner, conflicting initialization and mixed arguments must exit nonzero with redacted diagnostics. Tests use synthetic credentials and do not restore a backup or prove real recovery readiness.

## Offline Azure restore evidence review (#253)

Use the version-1 split-topology [release manifest](azure-release-rollback.md), sealed encrypted backup generation and aggregate JSON from the existing restricted `--verify-restored-database` command, run independently in an isolated recovery environment. The review does not run that command, restore anything or contact Azure. The existing six backup artifacts remain required (document unused components inside their encrypted artifacts).

The private evidence JSON has exactly the following fields:

| Field | Required input |
|---|---|
| format | integer 1 |
| release_sha256 | SHA-256 of canonical release JSON |
| backup_generation | existing sealed 32-hex generation |
| backup_manifest_sha256 | SHA-256 of exact canonical backup-manifest.json bytes |
| restored_environment | distinct approved recovery environment identifier |
| database_report_sha256 | SHA-256 of canonical aggregate database report JSON |
| rpo_target_seconds, rto_target_seconds | positive reviewed objectives, max 31 days |
| observed_rpo_seconds, observed_rto_seconds | measured nonnegative seconds, max 31 days |
| checks | exact boolean attestation map |

The check keys are network_isolated, intake_stopped, dispatch_stopped, relay_egress_blocked, roles_reviewed, tenant_isolation_reviewed, key_material_reviewed, outbox_reconciled, artifact_restore_reviewed. Record true only with independent evidence; false blocks the review. Canonical release/report JSON is ASCII, sorted keys, compact separators and exactly one trailing newline, using Python json.dumps(sort_keys=True,separators=(",",":"),ensure_ascii=True). The database report must be the exact three aggregate fields verified, schemaVersion and capabilityRoles. Expected count is auth+tenant (2), API (5), dispatch (2), DNS refresh (1), retention (1) when selected in the source release; no DSN profile in this split topology. The count alone cannot identify or authenticate individual checked roles.

```sh
python3 tools/azure/review_restore_evidence.py --release /private/releases/source.json \
  --backup-directory /private/backup-generation --database-report /private/restore/db-report.json \
  --evidence /private/restore/evidence.json
```

All inputs must be private, regular, owned files (0600) and the existing quiescent backup directory (0700). The tool recomputes all backup artifact hashes and compares the sealed manifest, release and database report digests; this can read large artifacts. Exit 0 means the supplied metadata is consistent and the review candidate has no listed blockers; exit 2 reports failed objectives/checks/schema/count, exit 1 refuses malformed or mismatched evidence. This does not prove that the report came from the restored database, the backup was encrypted, the attestations are true or a real restore was performed. Keep independently authenticated evidence and require operator approval before reopening service. No real restore or validation tag initiated. See ADR 0224.
