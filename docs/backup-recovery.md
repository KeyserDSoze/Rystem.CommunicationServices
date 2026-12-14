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

## Recovery gate

Restore only into an isolated environment with SMTP/network egress blocked and dispatch/DSN/capture disabled. Verify artifact integrity and decrypt using approved tooling; validate PostgreSQL schema, roles, tenant isolation, DKIM wrapping keys, Data Protection and retained spool/ledger/inbox integrity before any serving process. Reconcile ambiguous handoffs with independent relay evidence; never bulk replay or rewrite tokens. Independently validate DNS, certificates, relay restrictions, readiness and actual controlled end-to-end delivery. Require operator approval before reopening intake or dispatch. Test recovery regularly and record recovery point/time objectives and evidence separately. A verified manifest is not a successful recovery.

## Offline database capability check (#169)

In the isolated restored environment, run the application with the single argument `--verify-restored-database` (container example: append that argument to the application entrypoint). Supply the restricted runtime and tenant connection strings via private environment configuration; no initial password, development defaults or initialization flag. The command checks the existing schema, bootstrap presence and production database role guards even in a testing environment. Optional feature flags select which existing database capability roles are also verified (public API, DNS refresh, retention, dispatch, DSN intake); no HTTP listener, hosted worker, migration, socket binding or SMTP call is started. Aggregate JSON reports schema version and count of checked role capabilities; failure is generic and nonzero. A 60-second cooperative cancellation budget applies to guard operations, with existing provider timeouts also applicable. This is not a data consistency, key decryption, delivery or full restore proof. Test coverage reuses the actual restricted PostgreSQL role fixture; operational process acceptance is still required.

## Offline collector restoration gate (#170)

With all intake, dispatch, collectors and capture producers stopped, run `DsnCollector verify-restored-state <absolute-spool> <absolute-ledger> <absolute-inbox> <controlled-return-path> --confirm-offline`. Existing private structural inventories are checked sequentially under their individual locks (which may be created), not as a global snapshot. Require no outstanding packets, spool uncertainty, ledger temporary/held or legacy bindings, or ready/temporary capture packages. Report only counts of committed receipts, retained evidence, retired generations and staged packages. No keys, network, automatic repair, deletion or replay. Staged packages and receipts are structurally validated, not proof of delivery or cross-store consistency; independently reconcile restored database, external archives, relay evidence and ambiguous handoffs before enabling delivery. The command intentionally refuses even valid pending work until an operator establishes a safe recovery plan.

Standalone acceptance (#171, ADR 0142): CI supplies the actual built application apphost to the existing isolated restricted PostgreSQL role fixture. The process must exit with only the expected aggregate JSON; owner, conflicting initialization and mixed arguments must exit nonzero with redacted diagnostics. Tests use synthetic credentials and do not restore a backup or prove real recovery readiness.
