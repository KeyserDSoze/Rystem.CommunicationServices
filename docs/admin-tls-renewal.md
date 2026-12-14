# Administrative TLS renewal runbook

Issue #197, ADR 0168. This is offline readiness and a manual renewal procedure, not an ACME client or automatic certificate deployment.

1. Keep the administrative hostname private. For a publicly registrable hostname use an approved external ACME client with DNS-01 and staging first; do not open the admin ingress for HTTP-01. For private names use an organizational CA. Keep ownership verification for email domains and DKIM separate from TLS issuance.
2. Restrict DNS credentials to the required challenge zone/records, keep ACME account keys in protected storage, and remove challenge records after completion. Never put secrets in source control, process arguments, CI logs or portal files. Provider-specific authentication and automated renewal are follow-up work.
3. Stage the leaf followed by intermediate certificates in edge.crt, matching key in edge.key (0600), and independent upstream trust in upstream-ca.crt. Keep staging separate from live mounts. The reference NGINX runtime requires an unencrypted PEM key protected by filesystem access and encrypted storage; no secret-provider or encrypted-key integration yet. Provision the independent edge trust bundle outside the TLS directory.
4. Run `python3 tools/containers/check_admin_tls.py --tls-dir /private/staged-admin-tls --edge-trust /private/edge-ca.pem --hostname admin.example.test --minimum-days 30` (OpenSSL 3). Also run the structural preflight on the intended overlay. The offline check verifies the edge chain/hostname/key and expiry margin; upstream CA checks do not prove the actual upstream peer certificate.
5. In a maintenance window preserve the previous reviewed generation. Replace the entire dedicated TLS mount as a coherent generation, then explicitly recreate the admin container with the intended paths; do not overwrite individual live files while they may be read. Validate actual HTTPS using verify-deployment.py and browser/backend acceptance. Roll back to the previous unexpired reviewed generation if validation fails. Do not disable upstream certificate verification.
6. Schedule monitoring of certificate expiry and renewal independently. No automatic issuance, renewal, reload, DNS provider or production deployment is implemented by this increment.

## Verified staging of an externally renewed certificate (#241)

Use an independently approved ACME DNS-01 client (staging first) for a public DNS name, or a private CA for internal names. Export its leaf+intermediate chain and matching unencrypted runtime key to protected regular files, not ACME live-directory symlinks. Keep the key at mode 0600; use encrypted underlying storage. Separately review the edge trust and backend trust bundles.

```sh
python3 tools/containers/stage_tls_generation.py \
  --output /private/generations/admin-next \
  --leaf-chain /private/export/fullchain.pem \
  --private-key /private/export/privkey.pem \
  --upstream-ca /private/backend-ca.pem \
  --edge-trust /private/edge-ca.pem \
  --hostname admin.example.org --minimum-days 30
```

The destination parent must be owned by the operator, mode 0700, with no symlink ancestors or concurrent publisher. All three staged files are mode 0600. The tool verifies chain, hostname, matching key, expiry and backend CA properties before publishing a new directory. It does not replace an existing generation or activate any runtime mount. Failed staging removes its temporary directory; it cannot securely erase disk blocks. Review runtime UID ownership, actual upstream TLS and existing deployment preflight separately. Preserve the last reviewed unexpired generation for rollback.

This is an offline post-renewal staging step, not ACME issuance, DNS mutation, automatic renewal scheduling, Key Vault upload or deployment. No test tag or test run initiated. See ADR 0213.

## Certbot post-renewal staging hook (#259)

For a dedicated, independently reviewed DNS-01 Certbot lineage with exactly one public DNS SAN, install an operator-owned executable wrapper outside the repository. Certbot supplies RENEWED_LINEAGE and RENEWED_DOMAINS after successful issuance/renewal (see https://eff-certbot.readthedocs.io/en/stable/using.html#renewal). Example wrapper body, with trusted absolute paths:

```sh
#!/bin/sh
exec /usr/bin/python3 /opt/reviewed-rystem/tools/containers/certbot_stage_hook.py \
  --certbot-root /etc/letsencrypt --lineage mail.example.org --host mail.example.org \
  --output /private/email-generations --upstream-ca /private/backend-ca.pem \
  --edge-trust /private/public-ca.pem --minimum-days 30
```

Register only for the intended lineage through Certbot's approved renewal configuration; use a staging account/configuration and separate staging trust and output before production. Review the wrapper, checkout and permissions as code executed by the Certbot operator (often root); do not run a writable checkout as root. The hook requires matching lineage and single domain, only the matching numbered archive fullchain/privkey files, owned private key and private output directory. It stages and verifies the certificate, exact SAN and separate trust before publishing generation-N. Repeating the same verified bytes is idempotent; an existing different generation is refused. No shell command is constructed from hook inputs. Quiescent protected paths and no concurrent publishers are required. The numeric generation is a local Certbot lineage counter, not a global release ID.

The hook does not contact the CA, schedule renewals, update DNS, upload secrets, reload NGINX or activate a deployment. Configure DNS plugin credentials and renewal schedule independently; inspect successful staging and run the existing deployment acceptance before activation. A successful Certbot renewal is not evidence that the staging hook succeeded. No real hook run or validation tag. See ADR 0230.

## Certificate-only release review (#263)

After staging a new generation for a single public DNS SAN, review the current and proposed release manifests with `tools/containers/review_edge_rotation.py`. Use the same source revision, image digests, database/schema, key ring, foundation and nonsecret runtime hashes. The selected edge must change both certificate/key version pins under the existing secret names and nothing else; the upstream CA remains unchanged. This check is intentionally limited to the public-name split TLS release format.

```sh
python3 tools/containers/review_edge_rotation.py --current /private/releases/current.json \
  --candidate /private/releases/renewed.json --profile email-edge --host mail.example.org \
  --previous /private/email-generations/generation-1 --next-generation /private/email-generations/generation-2 \
  --edge-trust /private/public-ca.pem --minimum-days 30
```

The previous leaf must still pass offline checks with a one-day margin; the new leaf must meet the chosen margin, be distinct and expire later. Both generations must have the exact expected DNS SAN and independent upstream trust. This permits key reuse when the operator's policy allows it; a different certificate does not prove a different private key. The tool does not prove that the local certificate/key bytes match the stated Key Vault versions. Independently upload and verify exact pinned version bindings in an approved maintenance window, preserve the old generation, and perform live acceptance. Do not treat this as approval to deploy or as emergency recovery for expired certificates. No issuance, upload, activation, tests or tag. See ADR 0234.

### Serialized post-renewal publication (#264)

The Certbot hook now accepts only the direct canonical relative or absolute link to the numbered archive file, refusing indirect aliases and hardlinked material. The live/archive parent directories must also be operator-owned and non-writable by group/others. An advisory exclusive nonblocking Linux directory lock covers the full staging and publication operation: a second cooperating hook using the same output directory fails without modifying any generation. Use a protected local Linux filesystem that supports flock, one configured lineage per output directory, and ensure every publisher cooperates. This is not a defense against a privileged process replacing directories or changing source files concurrently. Keep trusted quiescent paths and explicit activation. See ADR 0235.
