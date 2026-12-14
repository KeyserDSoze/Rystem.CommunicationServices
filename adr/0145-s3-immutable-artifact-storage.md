# ADR 0145 — S3-compatible immutable artifact adapter

Status: accepted (#174, parent #10).

Inject trusted HTTPS S3 client and private bucket. Conditional single PutObject, exact retry on 412, bounded streamed verified read. No bucket/ACL/credential provisioning or public API. 409 or unexpected errors fail closed. SDK contract tests cover conditional request, replay, mismatch and bounded read. Real compatible-server acceptance remains mandatory.
