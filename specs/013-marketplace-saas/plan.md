# Implementation plan: Marketplace SaaS

**Spec**: [spec.md](./spec.md) · **Decision**: [ADR 0276](../../adr/0276-marketplace-saas-through-licensing-hub.md)

## Layout

| Layer | Content |
|---|---|
| `Domains/Marketplace` | Webhook signature, event and status rules, retry delays. |
| `Business/Marketplace` | Webhook intake, confirm, status, report and reconciliation cycles, Microsoft sign-in; ports. |
| `Infrastructures/Marketplace` | PostgreSQL store, hub client, Entra client. |
| `Applications/Marketplace` | Settings, webhook route, sign-in and portal routes, hosted worker. |
| Migration 071 | Tables, functions, triggers on `email_outbox`, Entra identity of administrators. |
| Role `rystem_marketplace` | Connection `PostgresMarketplace`; executes the webhook and worker functions only. |

## Where each part runs

| Profile | Webhook | Workers | Sign-in and views |
|---|---|---|---|
| Combined | yes | yes | yes |
| EmailApi (chart `api`) | yes | no | no |
| Dispatch (chart `dispatch`) | no | yes | no |
| Administration (chart `portal`) | no | no | yes |

The sending rules and the usage record are in the database, so the mail hosts need no setting.

## Verification

xUnit with PostgreSQL over HTTP and against stand-ins of the hub and Entra; migration from schema 70 with data; role guard tests; Python tests of chart, installer, edges and stack; Playwright with mocks and against the disposable stack with a fake hub and identity provider; a rehearsal against the real hub stack with its emulators. Nothing calls Microsoft or Azure.
