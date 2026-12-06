# MVP delivery order

Epic #1. All issues remain open until applicable test suites and GitHub Actions succeed.

| Issue | Scope |
|---|---|
| #2 | Domain policy and CI |
| #3 | PostgreSQL, tenant/admin bootstrap (children #11 persistence and #12 HTTP authentication; #13 organization lifecycle/audit/isolation, children #14 provisioning/tenant login and #15 membership/roles/audit, children #16 membership and #17 roles/isolation/audit, children #18 scoped role/RLS and #19 privileged paths/lifecycle/audit, children #20 restricted runtime and #21 audit/lifecycle/abuse controls, children #22 audit/rename/source limit, #23 tenant lifecycle, #24 retention/deployment verification) |
| #4 | Domain verification, identities, groups and keys (#25 TXT ownership, #26 lifecycle/diagnostics (children #29 domain lifecycle, #30 revalidation/resolver (children #32 manual limits/protocol tests, #33 periodic worker/public-zone policy (children #34 durable leases/worker, #35 public-zone/deployment resolver trust (children #36 explicit resolver/AD/TCP, #37 public suffix/private zones/deployment gates (children #38 PSL admission, #39 deployment trust/global budget/PSL maintenance (children #40 shared budget, #41 PSL freshness, #42 deployed DNSSEC/egress (children #43 cryptographic lab, #44 deployment acceptance (child #45 reusable probe and lab evidence))))))), #31 SPF/DKIM/DMARC/signing (children #46 publication diagnostics, #47 DKIM keys (children #49 authenticated crypto, #50 persistence/API, #51 lifecycle/signing), #48 effective policy/alignment)), #27 sender/group persistence, #28 API keys) |
| #5 | Outbox, outbound transport, retry, abuse prevention |
| #6 | Expo/Tamagui PWA, EN/IT, themes, Playwright |
| #7 | Single-container NGINX/API/UI; Docker Compose with PostgreSQL, storage, Mailpit and telemetry |
| #8 | ACME certificate lifecycle and DNS |
| #9 | Terraform Azure App Service and Container Apps |
| #10 | Storage, telemetry, backups and threat model |

Development: test first, implement minimal behavior, refactor, synchronize docs and ADRs. Use main; no production image or automatic issue closure until CI success.
