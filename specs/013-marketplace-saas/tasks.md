# Tasks: Marketplace SaaS

[Specification](spec.md) · [Plan](plan.md)

Each task starts with its test; observe the expected failure, implement, refactor.

- [x] T001 [013-US-04] Schema 071: tables, sending rules, usage record, receiving rule, upgrade from 70 with data.
- [x] T002 [013-US-02] Webhook signature, event rules and intake with provisioning (013-AC-03..08).
- [x] T003 [013-US-03] Hub client; confirm, reconcile and report workers (013-AC-06, 09, 13).
- [x] T004 [013-US-04] API, SMTP and portal refusals (013-AC-10, 11).
- [x] T005 [013-US-02] Microsoft sign-in and administrators (013-AC-15..18).
- [x] T006 [013-US-05] [013-US-06] Portal views in English and Italian (013-AC-14).
- [x] T007 [013-US-01] Settings, runtime profiles, roles, chart, installer, edges and their tests (013-AC-01, 02).
- [x] T008 Independent security review of webhook, provisioning and sign-in; fix findings test first.
- [x] T009 Disposable stack with fake hub and identity provider; rehearsal against the real hub stack; evidence.
- [x] T010 [013-US-03] Meters and configurable tag through usage record, batches, reports and settings (013-AC-20, 21).
- [x] T011 [013-US-05] [013-US-06] Cost in PAU from the hub's answers and reconciliation, in both views (013-AC-22); rehearsal against the real hub.

## Next slices (not started)

- Several services inside one customer organization.
- Per-organization sending limits and automatic abuse suspension.
