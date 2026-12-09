# ADR 0077 — Preserve native DSN ORCPT serialization in hard-bounce acceptance

Status: accepted (#106 correction).

CI 48195341744 passed the existing backend, DNSSEC, SMTP, deferred capture and parser acceptance. In the new permanent-failure case the local queue outcome, unique notification, Maildir capture, ENVID and Final-Recipient checks passed, but the independent Python check for Original-Recipient failed. Postfix upstream bounce_notify_util.c (https://github.com/vdukhovni/postfix/blob/master/postfix/src/bounce/bounce_notify_util.c) formats Final-Recipient as type; space address but emits the original ORCPT verbatim when present. Our SMTP submission sends ORCPT=rfc822;first@lab.test. This explains the overly specific space assumption; old logs did not contain the raw header value.

Accept precisely rfc822;address or rfc822; space address in the independent lab checker; still require exactly one field, exact case-sensitive address, known type, and all prior queue/ENVID/action/status checks. Add standalone Python parser self-test, invoked before the Docker build, for both representations and missing, duplicate, wrong-case, wrong-address, wrong-type and extra internal whitespace. The production .NET report parser already supports both forms; add focused regression tests without changing its grammar. Strengthen lab provenance by requiring exactly one local virtual delivery log of the generated notification ID to the dedicated feedback mailbox, not merely its generation. No DSN-derived evidence, external delivery, production privilege or schema change.

Full acceptance remains pending green CI. No claim that an arbitrary real-world remote 550 establishes recipient nonexistence.
