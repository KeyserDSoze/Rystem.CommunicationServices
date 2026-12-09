# ADR 0075 — Match native Postfix per-recipient log grammar

Status: accepted (#104 correction).

CI 48193406677 passed SMTP sink self-tests, TLS and positive/negative recipient probes, actual SMTP submission and capture of a stable deferred queue generation. The dedicated .NET acceptance failed at the non-null evidence assertion. Diagnostics showed that none of the captured defer lines used the previously assumed spaced delimiter.

Consult Postfix upstream bounce_append_service.c and mail_proto.h (https://github.com/vdukhovni/postfix/blob/master/postfix/src/bounce/bounce_append_service.c and https://github.com/vdukhovni/postfix/blob/master/postfix/src/global/mail_proto.h). The writer emits unspaced name=value, and omits original_recipient when the original and final address compare equal ignoring case. Support the actual grammar, splitting the first equals only. Do not silently normalize spaces or parse legacy human diagnostic lines. Maintain strict field allowlist, duplicate rejection, status/action compatibility, exact address case, capture identity and envelope original/final pair checks.

Require either an exact original_recipient or an exact dsn_orig_rcpt (rfc822; canonical address), and require both to agree when both occur. Missing original_recipient alone is not proof of equality; the envelope pair and explicit exact ORCPT are required. No relaxation for rewritten recipients or case-only differences. Diagnostic text can contain equals and is ignored. Update source-shaped synthetic tests, including native omission, missing/conflicting original identity, case mismatch, duplicates, malformed spacing, legacy text and diagnostic injection. Fix structural capture diagnostics to recognize native keys.

No production capture privileges or schema change (37). Real snapshot acceptance remains gated on full CI. This is format compatibility with independently captured evidence, not proof of actual production outcome provenance.
