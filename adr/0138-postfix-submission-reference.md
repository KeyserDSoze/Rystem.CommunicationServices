# ADR 0138 — Dedicated authenticated Postfix submission reference

Status: accepted (#167, parent #5).

Separate submission-only instance, mandatory incoming TLS/SASL, no trusted-network relay bypass, exact sender login map, authenticated TLS-verified upstream. External SASL, certificates, maps, egress and controlled DSN provenance are explicit prerequisites. Strict offline reference comparison of reviewed parameters/listeners/overrides, not full effective configuration validation. Fail on extra parameters or listeners and service overrides. Synthetic negative tests. No production provisioning or real mail.
