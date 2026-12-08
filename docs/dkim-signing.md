# DKIM MIME signing

The internal DkimMimeSigner infrastructure primitive takes trusted generated MIME bytes, a protected key envelope, the expected immutable key context and authorized From mailbox. It verifies the envelope context, requires a single matching From mailbox, prepares seven-bit MIME and returns final RSA-SHA256 DKIM-signed CRLF bytes. It rejects ambiguous sender headers, Bcc, Sender, Resent, pre-existing signatures and transport trace headers. Input and output are capped at 10 MiB. The signer uses MimeKit 4.18.2; independent verification uses distro python3-dkim.

Run the synthetic interoperability checks from the repository root on Linux with .NET 11 and python3-dkim installed:

```sh
export DKIM_FIXTURE_DIR="$(mktemp -d)"
dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --configuration Release --filter FullyQualifiedName~DkimMimeSignerTests
/usr/bin/python3 tools/dkim/verify-fixtures.py "$DKIM_FIXTURE_DIR"
rm -rf -- "$DKIM_FIXTURE_DIR"
```

The tests generate ephemeral RSA keys and plain/multipart messages. Only synthetic signed MIME and public DNS selector/TXT data are written; no private key. The verifier uses a local DNS lookup callback, verifies the complete wire bytes and rejects changes to signed body, From, Subject and attachment, missing keys and unrelated keys. CI runs these checks as part of the backend job.

This is not a public signing endpoint, a database lookup or a sending authorization check. The trusted dispatch service must first enforce tenant, sender, key and domain state and freshness, then handle revocation races and the final transport serialization (#57/#5). Do not alter or reserialize the signed bytes. Coordinated selector refresh and dedicated key access remain #57; secret provider, rewrapping and recovery remain #58/#10. No production signing enabled. See ADR 0026.

## Restricted signing capability (#59, schema 17)

PostgresDkimSigningStore is an internal, explicitly constructed component, not registered in the HTTP host. Validate its dedicated connection before use. The role may execute only rystem_dkim_signing_snapshot(uuid,uuid) and rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint); no table/column grants. The snapshot returns the encrypted envelope only for an active key of a currently active tenant and fresh claimed/enabled/non-retired domain with matching current selector proof. The current function returns a boolean only, fencing both domain and publication versions and exact key identity. SQL uses database time, tenant-first shared locking and schema-qualified security-definer functions with fixed search_path. The role is a trusted cross-tenant signing capability, not a tenant principal; IDs must originate from authorized dispatch, never from an HTTP caller.

CurrentDkimSigner checks admission, signs with the trusted expected From and discards bytes if the post-sign check fails. One nonqueuing slot per process; no distributed signing quota. No DB lock spans MIME crypto or SMTP. Revocation after the final check is still possible; this primitive does not authorize or perform transport handoff. #60 must integrate current sender/API-key state, coordinated DNS refresh, durable dispatch fencing and explicit handoff race semantics. #58 handles key ring/rewrap/recovery; rewrapping must advance the publication fence or equivalent material version. Do not register this component in the public host or enable production sending. See ADR 0027.

## SMTP TLS capture acceptance (#88)

The backend CI job also runs `bash tools/smtp/run-tls-lab.sh` on an isolated Linux runner after Release build (openssl, ca-certificates, python3-dkim and sudo required). The script temporarily installs a synthetic one-day loopback certificate and removes it on exit; never run it on a production/shared host. It requires both STARTTLS and implicit TLS captures to match the original wire byte-for-byte and pass independent DKIM verification with tamper controls. No actual Postfix/Mailpit deployment or external mail is exercised.

Update (#89): the disposable Postfix lab independently verifies both delivered Maildir copies with dkimpy, allowing trace headers and normalizing LF storage; see postfix-acceptance.md.

Update (#90): IOutboxDkimSigner returns signed MIME and exact nonsecret signing revision; schema 35 atomically rechecks current key/domain/publication with authorization/suppression/lease at begin. Revocation after commit remains possible; no hosted dispatch yet. See ADR 0056.

Update (#91): internal single-message dispatcher passes the exact signing revision into atomic begin before SMTP. No host activation or public signing endpoint. See ADR 0057.
