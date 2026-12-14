# ADR 0177 — Central capability data-source composition

Issue #206, parent #9. All host-created PostgreSQL capability pools use one explicit factory with no privileged connection fallback. Twelve infrastructure stores accept an owned NpgsqlDataSource while preserving string constructors; tenant can receive its own dedicated pool and keeps its existing non-dedicated development fallback. Existing role guards, SQL and disposal remain unchanged. This is a preparatory refactor; no new authentication mechanism or role grant. Synthetic no-network tests added; not executed.
