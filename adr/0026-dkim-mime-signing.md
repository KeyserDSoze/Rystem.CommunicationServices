# ADR 0026 — Internal MIME DKIM signing and independent verification

Status: accepted (#56, parent #55).

Use the established MimeKit library, pinned to 4.18.2 (NuGet; MIT), instead of implementing DKIM canonicalization ourselves. Its 4.x signing API is used explicitly; any upgrade, including the 5.x package split, must rerun interoperability tests. The infrastructure primitive accepts bounded MIME bytes, the existing encrypted key envelope, a separately supplied trusted immutable key identity and exact expected From mailbox. It is not exposed via REST or registered as a dispatch capability. It does not read the database or authorize sending. Call only with trusted generated outbound MIME, not arbitrary client-supplied raw messages.

Require a single From field and mailbox matching the expected address ordinally, with domain matching the key's canonical domain. Reject duplicate selected message headers, Bcc, Sender, Resent, previous DKIM/ARC and transport/authentication trace headers. Limit input and output to 10 MiB and message-level headers to 100. Prepare MIME for seven-bit transport, use relaxed header/body canonicalization, RSA-SHA256, DNS/TXT lookup and explicit signed header list including From, Subject, Date, Message-Id, recipients and MIME content headers. Serialize with CRLF and final newline using the same options as signing. Return the final signed bytes without modifying input; do not reserialize or alter signed fields/body after signing. No partial body signing. SMTP transport integration and its serialization behavior require separate tests.

Open the envelope only using the expected trusted context (ADR 0022), then import the transient PKCS#8 material into the signing provider and zero the exported byte buffer. Dispose the RSA handle. Bouncy Castle and native/managed providers may retain internal copies that cannot be deterministically zeroed; this does not guarantee complete memory erasure. No secrets or message payloads are logged. No new schema or DB permissions.

CI uses xUnit to create plain and multipart synthetic messages with ephemeral keys. A separate Python dkimpy verifier receives only the final MIME bytes and public TXT records, resolves the exact selector locally (no external DNS), checks RSA key size >=2048 and verifies both signatures. Tamper controls modify body, subject, From and attachment and must fail; missing or unrelated DNS keys also fail. This exercises the actual published RSA DER encoding, not just a local RSA signature round trip. Fixtures contain no production data or private keys and stay in the temporary runner directory.

Before dispatch, #57 must resolve the currently active key using restricted capabilities, verify current tenant/domain/selector proof and sender authorization, fence stale work and integrate coordinated refresh. #58/#10 cover secret custody, rewrap/recovery and deployment. The primitive alone must never authorize a message or become a generic signing oracle. Real SMTP interoperability and deployment trust remain #5/#44. No production release.

References: https://www.nuget.org/packages/MimeKit/4.18.2, https://www.rfc-editor.org/rfc/rfc6376, https://www.rfc-editor.org/rfc/rfc8301, https://pypi.org/project/dkimpy/.

Update (#59): ADR 0027 introduces restricted signing snapshots and version checks. Dispatch integration/coordinated refresh remain #60; KEK custody #58.
