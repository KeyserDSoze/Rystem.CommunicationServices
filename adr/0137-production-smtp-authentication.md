# ADR 0137 — Production SMTP relay authentication

Status: accepted (#166, parent #5).

Require explicit paired SMTP credentials at enabled hosted dispatch startup outside Development/Testing. Existing isolated lab fixtures remain supported. Mandatory TLS and certificate validation unchanged. No ambient credentials, anonymous fallback, new deployment or automatic enablement. Configuration tests cover both TLS modes and missing pairs. Actual relay acceptance remains separate.
