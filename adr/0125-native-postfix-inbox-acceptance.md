# ADR 0125 — Native Postfix capture through supervised inbox

Status: accepted (#153, parent #5; depends on #149/#152).

Extend existing real mixed-recipient lab after native envelope/outcome retention and independent DSN correlation. Release ledger lock, use actual publish-capture process and actual supervised run-inbox with private directories and key. Before local intake acknowledgement assert exact authenticated wire, selected token, staged package and pending packet, no applied receipt. After acknowledgement assert one hard recipient write and committed applied receipt, no quarantine. Restart with different capture ID and same exact report, verify stage deduplication retains receipt with no second pending packet. Original report, staged package bytes and ledger evidence retained. Existing delivery-only acceptance remains separate; no production capture or deployment.
