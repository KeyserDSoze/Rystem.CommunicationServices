# ADR 0141 — Conservative restored collector structural gate

Status: accepted (#170, parent #10; relates #5).

Explicit maintenance isolation, separate private spool/ledger/inbox, existing structural scans with sequential exclusive locks. Reject any outstanding packet, uncertainty, legacy binding, ready/temporary capture; aggregate committed/staged counts only. No key, HMAC, cross-store consistency proof, archive verification, delivery, replay or repair. Actual process fixture covers blocked states, lock, unchanged data and absent key. Reject mixed restored-database command arguments before host construction.
