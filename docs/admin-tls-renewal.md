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
