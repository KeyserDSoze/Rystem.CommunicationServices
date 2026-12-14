# Offline release comparison and rollback gate

Issue #249, ADR 0220. This is a conservative image-only compatibility review, not a release publisher, a Terraform plan parser or proof of recoverability.

For each reviewed deployment, record a private ASCII JSON manifest (regular file owned by the operator, mode 0600, no symlinks/hardlinks). The exact version-1 fields are:

| Field | Contract |
|---|---|
| format | integer 1 |
| revision | full 40-hex source commit |
| environment | operator-reviewed environment identifier |
| database_generation | stable nonzero 32-hex generation identifier of the actual database lineage |
| schema_version | independently verified integer schema version |
| foundation_sha256 | SHA-256 of reviewed nonsecret foundation configuration |
| keyring | null without administration; otherwise account, container, application_name, vault, key_name, key_version |
| workloads | explicit map of selected workload names |

Each workload has exactly image_digest (sha256:...), runtime_config_sha256 (hash of reviewed canonical nonsecret configuration excluding the image digest), and secret_versions (map of exact slot names to objects containing name and pinned version, never values). Allowed slots: administration backend-pfx/backend-password; admin-portal and email-edge edge-crt/edge-key/upstream-ca; email-api api-pfx/api-password; dispatch DkimWrappingKey/SmtpPassword; health, dns-refresh and retention none. Secret names must be distinct across workloads. This format is for the reviewed split TLS topology, not legacy combined hosts or every possible future workload.

The operator must derive both manifests from actual reviewed deployment evidence, using the same canonical configuration hashing process, including activation flags, endpoint settings, identity attachments and nonsecret key identifiers. Do not include passwords, tokens, private keys, raw connection secrets, or hashes of low-entropy secrets. A matching hash is not a signature or evidence that a referenced resource exists.

```sh
python3 tools/azure/release_rollback.py --current /private/releases/current.json --target /private/releases/previous.json
```

Exit 0 means only that supplied metadata admits an image-only candidate; exit 2 reports differences blocking that path, and exit 1 refuses invalid input. No changes are made. Topology, schema, database lineage, key ring, foundation, runtime config and secret-version differences block image-only rollback. The tool does not verify commit ancestry or deployment provenance.

Before any actual rollback, require explicit operator approval, independent validation of image availability and trust, database compatibility and recovery evidence, worker quiescence and durable outbox reconciliation. Never automatically replay uncertain SMTP handoffs or restore expired/retired secrets. An image rollback cannot undo delivery, migrations or retention deletion. No deployment, tests or validation tag initiated.

The optional `metrics-collector` workload (#252) uses the exact two slots `server-crt` and `server-key`. Record its image, reviewed runtime configuration and secret versions as for other workloads. Collector presence does not imply metrics publishing or recovery acceptance.

## Managed collector mutual TLS (#258)

The version-1 manifest additionally accepts optional `client-ca` on `metrics-collector`, and optional paired `metrics-client-pfx` / `metrics-client-password` slots on `email-api`, `dispatch`, `dns-refresh` or `retention` (in addition to their base slots). A publisher pair is invalid without the collector's client CA reference. All names remain distinct across workloads. The operator must record the actual selected publishers, flags, trust configuration and identity attachments in the reviewed nonsecret runtime hashes; the manifest cannot infer them from a hash. Any change in a credential or CA reference blocks image-only rollback; preserve prior valid versions and review CA/leaf compatibility before activation. Legacy server-only manifests remain valid. No rollback or tag initiated.

## Reconcile a release with its reviewed Terraform inventories (#262)

Export the exact values of runtime_workload_inventory and runtime_secret_reference_inventory as separate JSON objects (not the all-output wrapper) from an independently reviewed plan or state. Store each as a private operator-owned regular file (0600). Run:

```sh
python3 tools/azure/reconcile_release_inventory.py --release /private/releases/source.json \
  --workload-inventory /private/review/workloads.json --secret-inventory /private/review/secrets.json \
  --prefix rystem-lab --vault-name rystem-lab-vault
```

The strict split TLS release contract requires exact workload set, deterministic names, repositories, digests, expected ports, allowed private visibility, and matching named secret versions with intended reader identity names. Unbound grants are deliberately refused for release-ready review. The inventory and manifest are operator-supplied metadata; this check does not establish that they come from the same real deployment, recompute configuration hashes, inspect actual RBAC, verify image provenance or authorize activation. Preserve the independently reviewed source evidence and do not put Terraform state or raw secret values into the review files. No Terraform or cloud command is executed by the tool. See ADR 0233.
