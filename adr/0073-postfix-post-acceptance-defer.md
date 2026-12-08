# ADR 0073 — Defer after accepted SMTP handoff in the lab

Status: accepted (#104 correction).

CI 48187097452 passed compilation, ordinary backend tests (including #105 spool), DNSSEC and original Postfix delivery acceptance, then failed the positive listed-recipient RCPT check in the deferred instance. The recipient-specific retry transport can be rejected at SMTP recipient validation, before there is a queue generation to observe. Do not weaken the existing positive or negative recipient tests.

Keep virtual mailbox validation and exact first@lab.test transport map, now pointing to smtp:[127.0.0.1]:2526. A separate disposable Python standard-library sink listens only inside the container on loopback, accepts only the expected synthetic sender, rejects the synthetic recipient with 450 4.2.0, never accepts DATA or forwards mail. Probe the sink directly before sending the queued test message. Inbound mandatory TLS/no-open-relay controls unchanged; loopback-only sink uses no TLS and is not a production setting. No published listener or external delivery. Keep queue backoff and stable capture checks.

Postfix postconf(5) documents backwards_bounce_logfile_compatibility=yes by default, which emits legacy records alongside modern structured fields (https://www.postfix.org/postconf.5.html#backwards_bounce_logfile_compatibility). Set no only for the disposable deferred instance so the actual per-message status log uses the strict supported modern format. Emit structural field names only for synthetic capture diagnostics. Actual real snapshot parser compatibility still needs green CI. No schema or production code change; no live collector.
