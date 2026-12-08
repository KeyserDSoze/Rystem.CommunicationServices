# ADR 0072 — Scope deferred lab transport to one recipient

Status: accepted (#104 correction).

CI 48185306115 passed ordinary tests and the existing delivery laboratory, then failed the recipient refusal probe on the second instance. Do not weaken the no-open-relay or unknown-recipient assertion. Keep default virtual_transport=virtual and mailbox maps, use a transport map for the single already listed synthetic recipient first@lab.test, routing only that address to the deterministic local retry transport. Capture checks both default and exact mapped transport. Probe includes synthetic recipient and SMTP status on failure. No external delivery, no production settings. Retest entire workflow; further parser compatibility remains subject to real lab acceptance.
