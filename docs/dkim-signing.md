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
