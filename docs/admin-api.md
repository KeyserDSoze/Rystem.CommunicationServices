# Administrator HTTP API

All paths use the same origin as the future portal. Production requires HTTPS. Production initialization is offline; see [restricted database runtime](database-runtime.md) for role grants and configuration. Development/Testing can still initialize at startup. No default production password. Login accepts optional tenantId; omit it for the bootstrap administrator. See [organization provisioning](organizations.md).

Local development only, with a disposable PostgreSQL database:
```sh
ASPNETCORE_ENVIRONMENT=Development Administration__AllowDevelopmentDefaults=true ConnectionStrings__Postgres='Host=127.0.0.1;Database=rystem_test;Username=rystem;Password=rystem_test' dotnet run --project src/backend/Applications --urls http://127.0.0.1:8081
```
Username/password admin/admin on fresh database; replace immediately. For the portal with live reload on the same origin, run `npm run dev` in `src/frontend` ([portal](frontend.md#development-with-live-reload-012-phase-2)); to try the whole product with one command, see [getting started](getting-started.md#try-it-on-your-machine). Use a dedicated application database separate from tests. For liveness-only diagnostics explicitly set Administration__Enabled=false.

| Method | Path | Result |
|---|---|---|
| GET | /api/health | Liveness |
| GET | /api/admin/auth/csrf | Request token; stores antiforgery cookie |
| POST | /api/admin/auth/login | JSON username/password/optional tenantId and code; 200 public state and session cookie, known-browser cookie after a code, 401 `invalid_credentials`, `mfa_required` or `mfa_invalid`, 429 throttled |
| GET | /api/admin/auth/me | Authenticated state incl. mustChangePassword, mfaEnrollmentRequired and mfaVerified |
| GET | /api/admin/auth/mfa | `enrolled` and `recoveryCodesRemaining` of the own account |
| POST | /api/admin/auth/mfa/enrollment | New TOTP `secret` and `uri`, shown once; JSON password and code to replace a factor in use |
| POST | /api/admin/auth/mfa/confirm | JSON code; returns ten `recoveryCodes` once and ends every session of the account |
| POST | /api/admin/auth/mfa/recovery-codes | JSON password and code; ten new `recoveryCodes`, the earlier ones stop working |
| POST | /api/admin/auth/password | JSON oldPassword/newPassword; 204 and all prior sessions invalidated |
| POST | /api/admin/auth/logout | 204; revokes current session |
| GET | /api/admin/profile | 200 after password replacement and second factor; 401 anonymous, 403 first access |
| POST | /api/admin/organizations | Platform admin only; creates organization and first admin |
| GET | /api/admin/organizations | Platform admin only; bounded organization list |
| POST | /api/admin/organizations/{id}/active | Platform admin only; suspend/reactivate tenant |
| GET | /api/admin/organizations/current | Current tenant only, after password replacement |
| GET | /api/admin/organizations/current/audit | Recent own-tenant audit events, limit 1–100 |
| POST | /api/admin/organizations/current/name | Rename own organization with CSRF |
| GET | /api/admin/organizations/current/administrators | List own tenant administrators |
| POST | /api/admin/organizations/current/administrators | Create administrator with mandatory password change |
| POST | /api/admin/organizations/current/administrators/{id}/enabled | Set enabled state, revoke prior sessions |
| POST | /api/admin/organizations/current/administrators/{id}/reset | JSON temporaryPassword and the own code; reset another administrator of the same organization and remove their second factor |
| GET | /api/admin/email/readiness | What the own organization still needs before it can send |
| GET, POST | /api/admin/email/transport | Read or save how the own organization delivers ([delivery](#delivery)) |
| POST | /api/admin/email/transport/test | Connect and authenticate to the saved own relay; sends nothing |
| GET, POST | /api/admin/email/delivery/organizations/{id} | Platform admin only; which delivery options an organization may use |
| GET, POST | /api/admin/email/delivery/platform-relay | Platform admin only; the platform relay |
| POST | /api/admin/email/delivery/platform-relay/test | Platform admin only; test the saved platform relay |
| GET | /api/admin/auth/entra | `{enabled}`: whether Sign in with Microsoft is offered ([marketplace](marketplace.md)) |
| POST | /api/admin/auth/entra/start | `{url}` at Microsoft, and a ten-minute state cookie |
| GET | /api/admin/auth/entra/callback | Microsoft's way back; redirects to `/?entra=signed-in`, `code`, `choose`, `unknown` or `failed` |
| GET | /api/admin/auth/entra/pending | What is left to do after Microsoft: `step`, the visitor's identifiers, organizations to choose from |
| POST | /api/admin/auth/entra/select | JSON `organizationId`, when the person administers several |
| POST | /api/admin/auth/entra/second-factor | JSON `code`, when Microsoft did not report a second factor |
| POST | /api/admin/auth/entra/cancel | Gives up what is left to do; it expires by itself after five minutes |
| POST | /api/admin/organizations/current/administrators/entra | JSON `objectId` and `label`: a colleague of the organization's Microsoft directory |
| GET | /api/admin/marketplace/subscription | The own organization's plan and state; quantities per meter and per service; the hub's monthly fee where it gives one, and its cost per day and per report (`null` is not yet rated) |
| GET, POST | /api/admin/organizations/current/services | The own organization's [services](../specs/014-organization-services/spec.md), or add one with JSON `name` |
| POST | /api/admin/organizations/current/services/{id}/rename | JSON `name` and `version` |
| POST | /api/admin/organizations/current/services/{id}/archive, /restore | JSON `version`; nothing is deleted, and the first service cannot be archived |
| GET | /api/admin/marketplace/subscriptions | Platform admin only; every purchase with backlog per meter, the hub's quantities, the cost of its latest three days, and errors |

**Services.** Lists of domains, senders, sender groups, API keys, templates, messages, receiving domains, mailboxes and aliases accept `serviceId` to show one service, and each item says its `serviceId` (last in the query of the paged email lists). Adding a domain, sender group or template takes an optional `serviceId`, the first service when omitted; a sender, alias or mailbox address has its domain's service, and an API key that of what it is granted.

Send X-CSRF-TOKEN from csrf response with every POST, including login and logout. Fetch a new token after logging in/out; cookies are automatically sent by same-origin browser requests. Never store session tokens in local storage. All admin responses are no-store. Login and password changes are throttled in PostgreSQL (429 with Retry-After; see [sign-in limits](#sign-in-limits)). Password replacement requires at least 15 characters, a different password and the previous password; sign in again afterwards.

See [administrator membership](administrators.md) for payloads and status codes. Organization provisioning, membership and their audit events are implemented; broader audit, tenant lifecycle and database isolation remain #17. Production NGINX/Azure trusted TLS termination and shared Data Protection key ring are not yet implemented. See ADR 0004 and issues #7, #9, #13.

See [database isolation](database-isolation.md) for the optional restricted membership/current-organization connection. Production requires separate auth and tenant roles (#20); remaining audit/lifecycle/abuse controls are #21.

See [audit and organization settings](administration-audit.md).

## Second factor

Every administrator signs in with a password and a code ([ADR 0258](../adr/0258-administrator-second-factor.md)). Until the account has a factor, the session can only read its state, change the password, enrol and sign out; everything else answers 403. Enrolment:

1. Replace the initial password and sign in again.
2. `POST auth/mfa/enrollment` and add the key to an authenticator app (SHA-1, 6 digits, 30 seconds).
3. `POST auth/mfa/confirm` with a code within 10 minutes. Store the recovery codes, then sign in with the next code.

`code` takes a six-digit code or one recovery code; spaces, hyphens in recovery codes and letter case are ignored. Each code works once. Recovery codes and keys are never returned again, logged or audited. `Administration__RequireMfa=false` is accepted only in Development and Testing.

## Sign-in limits

A successful login with a code also sets `__Host-rystem-device` (90 days), which makes that browser known for the account. It grants no access.

| Request | Limit per minute |
|---|---|
| Browser known for the named account | 5 for that browser, and nothing else |
| Any other browser | 5 per account and client, 20 per account, 20 per client |

Unknown account names have limits of the same shape, kept per name, and never use an existing account's budget. With the right password, code attempts from browsers that are not known are limited to 5 a minute for the whole account, and ten wrong codes in a row stop them for 15 minutes (again after each further wrong one, until a correct code). Password change and every confirmation with a password or code share 5 attempts per account a minute. Known browsers are forgotten when the password changes (the browser that changed it is remembered again) or the account is disabled.

The client address is the direct peer. Only the proxy named by `Administration__TrustedProxyAddress` may supply it in `X-Forwarded-For`; a request from that address without one valid value, or over plain HTTP, is refused with 400. Forwarded headers from anyone else are ignored.

See [organization lifecycle](organization-lifecycle.md) for active status and session revocation. Suspended organizations cannot authenticate.

Email domain routes: see [domain registration and DNS verification](email-domains.md). All writes require CSRF and use the authenticated tenant.

## DNS records

Specification 005 ([ADR 0262](../adr/0262-tenant-dns-records-and-manual-setup.md), [tenant guide](dns-records.md)). All routes answer for a current domain of the signed-in organization; the POSTs require CSRF.

| Route | Behaviour |
|---|---|
| `GET email/domains/{id}/dns` | The records to publish. Asks no DNS question; `check` is null |
| `POST email/domains/{id}/dns/verify` | The same with a `check` per record. Read-only: records no proof. Reserves two manual DNS attempts (`429` with `Retry-After: 60`); `409 version_conflict` if the domain changed meanwhile |
| `POST email/domains/{id}/dns/settings` `{"spfInclude":"spf.provider.com"}` | The include of the organization's own relay for this domain; null or empty removes it. `409 conflict` unless the own relay is selected, `400` if not a host name. Audited as `domain.dns_settings_saved` |

The answer holds `domainId`, `domain`, `zone` (the registrable domain), `claimed`, `verified`, `enabled`, `policyAllowed`, `transport` (the usable selection or null), `spfInclude` (`value`, `source` `platform` or `organization`, `editable`), `dkim` (`disabled`, `none`, `present`), `checkedAt` and `records`. Each record has `id`, `purpose` (`ownership`, `dkim`, `spf`, `dmarc`), `name`, `relativeName`, `type`, `value` (null when it cannot be computed yet), `ttl`, `requirement` (`required`, `recommended`), `key` (`id`, `status`, `publicationVerified`, or null) and `check`.

`drift` is null until a scheduled comparison ran: `checkedAt`, `failure` (null or why the zone could not be read) and `records` that are not as published: `name`, `type`, `state` (`missing`, `changed`, `not_published`), `observed`, `since`, `checkedAt`.

`check.status` is `published`, `missing`, `different`, `conflict`, `unavailable` or `not_configured`. `check.reason` is null or one of `not_found`, `value_mismatch`, `multiple_records`, `cname_conflict`, `name_doubled`, `quoted_value`, `dns_unavailable`, `not_configured`, `spf_include_missing`, `spf_invalid`, `spf_redirect`, `spf_too_many_lookups`, `spf_allows_all`, `dmarc_invalid`. `check.observed` holds only the values relevant to the record (at most 5 of 1,000 characters); `check.suggestedValue` is the single value to publish instead of an existing record.

`MailPlatform__SpfInclude` on the administration host is the include for the platform relay, one host name such as `spf.example.net`; anything else stops startup.

### Provider connections and apply

Off unless `EmailDns__Provisioning__Enabled` and the provider's `…__Enabled` (`AzureDns`, `Cloudflare`, `Route53`, `GoogleCloudDns`) are true ([one-click apply](dns-providers.md), [ADR 0263](../adr/0263-dns-provider-adapters.md)). Everything needs a ready session; the POSTs require CSRF.

| Route | Behaviour |
|---|---|
| `GET email/dns/connections` | `azureDns` (`enabled`, `managedIdentity`, `servicePrincipal`), `providers` (`cloudflare`, `route53`, `googleCloudDns`: can be connected), `simulated`, `consentVersion`, `connections` of the organization. Never a secret |
| `POST email/dns/connections` | `provider`, `credential`, `zoneResourceId`, `recordTypes` (`TXT`, `MX`), `consentVersion`, `accepted` and the credential's fields (table below). The zone must contain a domain of the organization. `201` with the connection; `status` is `active` or `check_failed` |
| `POST email/dns/connections/{id}/check` | Reads the zone and records the result |
| `POST email/dns/connections/{id}/credential` | The fields of the connection's credential. Replaces it and checks |
| `POST email/dns/connections/{id}/revoke` | Erases the secret and cancels waiting operations. Deletes no record |
| `POST email/domains/{id}/dns/plans` `{"connectionId":"…"}` | `201` with `id`, `expiresAt` (10 minutes), `blocked` (null, `name_servers_mismatch`, `name_servers_unverified`, `delegated`) and `changes`: `id`, `purpose`, `name`, `type`, `kind` (`create`, `add_value`, `satisfied`, `replace`, `remove`, `manual`, `blocked`), `ttl`, `add`, `remove`, `current`, `requiresApproval`, `reason`; `rollbackOf` is null here. Writes nothing |
| `POST email/domains/{id}/dns/plans/{planId}/apply` `{"approvedChangeIds":[…]}` | Submits the safe changes and the approved ones. `202` with the operation; `200` with the same operation when already submitted |
| `POST email/domains/{id}/dns/operations/{operationId}/rollback` | A preview that undoes what the operation applied, answered like `plans` with `rollbackOf`; submit it with `apply`. Changes made since are `blocked` with reason `changed_outside`, a revoked DKIM key with `key_revoked`. `409 dns_not_reversible` for an undo, an unfinished operation or one that applied nothing |
| `GET email/domains/{id}/dns/operations` | Operations of the domain, newest first |
| `GET email/domains/{id}/dns/operations/{operationId}` | `state` (`pending`, `applying`, `applied`, `partially_applied`, `conflict`, `failed`, `uncertain`, `cancelled`) and `results`: `changeId`, `name`, `type`, `state`, `added`, `removed`; `rollbackOf` names the operation undone |

| `provider` | `credential` | Fields | `zoneResourceId` |
|---|---|---|---|
| `azure_dns` | `managed_identity` | none | `/subscriptions/{id}/resourceGroups/{group}/providers/Microsoft.Network/dnsZones/{domain}` |
| `azure_dns` | `service_principal` | `directoryId`, `applicationId`, `clientSecret` | as above |
| `cloudflare` | `api_token` | `apiToken` (the Global API Key answers `400 dns_account_credential`) | `cloudflare/{zone ID}/{domain}` |
| `route53` | `access_key` | `accessKeyId` (`AKIA…`), `secretAccessKey` | `route53/{hosted zone ID}/{domain}` |
| `google_cloud_dns` | `service_account` | `serviceAccountKey` (the key file as a string) | `google/{project}/{managed zone}/{domain}` |

Platform administrator only, for the platform's managed identity:

| Route | Behaviour |
|---|---|
| `GET platform/dns/zone-grants` | `managedIdentity`, `simulated`, `grants` |
| `POST platform/dns/zone-grants` `{"organizationId":"…","zoneResourceId":"…"}` | Assigns a zone to one organization; `409 already_exists` if assigned |
| `POST platform/dns/zone-grants/{id}/revoke` | Ends the assignment |

Provider calls are limited to 30 a minute per organization (`429`).

## Send readiness

`GET email/readiness` ([ADR 0259](../adr/0259-send-readiness.md)) answers about the signed-in administrator's own organization, the platform's included. It needs a ready session (password replaced, second factor enrolled).

```json
{"state":"attention","publicApiBaseUrl":"https://mail.example.com","exampleSenderId":"…","exampleFrom":"news@example.com",
 "checks":[{"code":"dns_proof","state":"attention","reason":"expiring","until":"2026-01-01T10:00:00Z"}]}
```

`state` is `blocked` if any check is blocked, otherwise `attention` if any asks for attention, otherwise `ready`. Each check is `ok`, `attention` or `blocked`:

| Code | Reasons when not `ok` |
|---|---|
| `domain_verified` | blocked `no_domain`, `not_verified` |
| `dns_proof` | blocked `waiting`, `expired`; attention `expiring` (under 11 hours), `expired` (another domain), `refresh_disabled` (`until`: when the first proof lapses) |
| `dkim_active` | blocked `disabled`, `waiting`, `no_key`; attention `expiring` (under 11 hours) |
| `sender_enabled` | blocked `waiting`, `no_sender` |
| `api_key` | blocked `waiting`, `no_key` (no live key granted to a usable sender, directly or through an enabled group) |
| `transport` | blocked `no_transport` (nothing usable selected: messages are refused), `transport_not_allowed` |
| `queue` | blocked `full` (10,000 unfinished messages), `bounce_hold`; attention `delayed` (a message waiting over 5 minutes) |
| `retention` | attention `disabled`, `overdue` (content of a message finished over 31 days ago still stored) |
| `public_api` | attention `no_url` |
| `test_message` | attention `none_recent` (the relay accepted nothing in the last 7 days) |

`exampleSenderId` and `exampleFrom` are a sender for the example request: one that a live key may use, otherwise one on a ready domain, otherwise null. `waiting` means an earlier step must be done first. `disabled` and `refresh_disabled` are reported only by a combined host, which would run that worker itself; with split processes only the data shows whether they run. Nothing here promises delivery, and no recipient, subject or body is read.

`publicApiBaseUrl` comes from the optional `Portal__PublicApiBaseUrl`, shown to administrators as the address their applications call. It must be an absolute `https` URL without user information, query or fragment, otherwise the host does not start.

## Delivery

Specification 002 ([ADR 0261](../adr/0261-relay-delivery-units.md)). An organization selects `platform_relay` or `tenant_relay`; `direct` is refused until it exists. A new organization has selected nothing, and the public API answers `409 transport_not_configured` until it does. Organizations that existed before schema 47 have the platform relay selected.

`GET email/transport` returns `selected`, `status` (`selected`, `not_configured`, `not_allowed`, `unavailable`), `allowed`, `relay` (`host`, `port`, `tls` as `starttls` or `implicit`, `username`, `passwordSet`; never the password), `returnPathMode`, `retryWindowHours` and `revision`. `POST email/transport` takes `selected`, `relay` (`host`, `port`, `tls`, `username`, `password`), `retryWindowHours` (1–120), `returnPathMode` (`sender`, or `aligned` when the platform has a bounce host; used when the own relay is selected, the platform relay has its own) and `expectedRevision`. Without a `password` the stored one is kept only if host, port, security and username are unchanged. An own relay must resolve to public addresses and use port 465, 587 or 2525.

The platform relay saved in the portal replaces the deployment's `EmailSmtp` settings, with no fallback to them.

## Attachments

`GET` and `POST email/attachment-policy`: the organization's [attachment and scan policy](attachment-policy-administration.md) (specification 001).

## Unsubscribes

Specification 002. `POST email/unsubscribes/list` takes `limit` (1–100, default 50) and `after` (`senderAddress` and `address`, as returned in `nextAfter`) and returns `entries` (`senderAddress`, `address`, `createdAt`) in that order. `POST email/unsubscribes/remove` takes `senderAddress` and `address`: `204`, or `404 not_found`. Both need CSRF; the removal is audited without the address.

Platform administrator only: `GET` and `POST email/delivery/unsubscribe` read and set `publicBaseUrl`, where hosted links point: `https://host` or `https://host:port`, or null to remove it.

## Messages

Specification 002 ([ADR 0265](../adr/0265-portal-messages-and-test-send.md)). For a current administrator of the organization. No answer holds a message body.

| Request | Answer |
|---|---|
| `GET email/messages` | `items`, newest first, and `next` (pass it as `after`, or null) |
| `GET email/messages/{id}` | one message, or `404` |
| `POST email/messages/test` | `202` with `id` for `{"senderId":"…","recipient":"…"}` |

The list takes `limit` (1–100, default 25), `after`, `state`, `sender` (sender ID), `from` (inclusive) and `to` (exclusive), both as `yyyy-MM-ddTHH:mm:ssZ`. The edge proxy admits these parameters only in that order.

A message has `id`, `createdAt`, `completedAt`, `origin` (`api_key` or `portal_test`), `state`, `failure`, `senderId`, `from`, `subject`, `retained`, `recipients` and `deliveries`. A recipient has `address`, `kind` (`to`, `cc`, `bcc`), `state` (`pending`, `deferred`, `accepted`, `rejected`, `expired`, `failed`, `uncertain`), `replyCode`, `enhancedStatus`, `updatedAt` and `bounce` (`bounced`, `delayed` or null). A delivery has `transport`, `state`, `attempts`, `nextAttemptAt`, `expiresAt`, `reason`, `replyCode`, `enhancedStatus` and `completedAt`. `subject` and addresses are null once the content is removed, 30 days after the message finished. The detail of one message (`GET /api/admin/email/messages/{id}`) also has `events`, oldest first, kept for 30 days: `sequence`, `type`, `occurredAt`, `recipientIndex` (null for the message itself), `transport`, `attempt`, `smtpCode`, `enhancedStatus` and `reason`, with the values of the [public events](public-email-api.md#events). The list has no `events`.

| State | Meaning |
|---|---|
| `pending` | Waiting to be sent, or to be tried again |
| `sending` | An attempt is running |
| `accepted_by_transport` | The mail relay accepted it. This does not prove that it reached a mailbox |
| `failed` | Not sent and not tried again |
| `uncertain` | The connection broke during the handoff: it may have been sent and is not sent again |

A test message has a fixed English subject and text written by the server, takes the same authorization, suppression, signing and delivery path as API mail, and counts against the organization's 200 messages a minute. At most ten are accepted in any hour. It needs an enabled sender on a verified domain and a usable delivery option, but no API key, and no API key can read its status. A refused test stores nothing:

| Code | Status | Meaning |
|---|---|---|
| `recipient_invalid` | 400 | Not one complete address |
| `sender_not_ready` | 409 | The sender or its domain cannot send now |
| `transport_not_configured` | 409 | No usable delivery option is selected |
| `recipient_suppressed` | 409 | The address is on the suppression list |
| `sending_on_hold` | 409 | Sending is held after repeated bounces |
| `test_limit_reached` | 429 | Ten tests in the last hour; see Retry-After |
| `throttled` | 429 | The organization's minute budget is used up |
| `limit_reached` | 409 | Too many messages are waiting |

A test for a domain whose DKIM signature is not ready is accepted like API mail and then waits with reason `signing_unavailable`.

## Mailboxes

With `Mail:Enabled`, `/api/admin/mail` manages [mailboxes](mailboxes.md) of the signed-in organization. Reads are `GET /domains`, `/mailboxes`, `/mailboxes/{id}`, `/aliases`, `/users`, `/settings`. Changes are `POST` with CSRF: `/domains/{id}/enable` (`postmasterMailboxId`), `/check`, `/disable`, `/catch-all` (`mailboxId`); `/mailboxes`, `/mailboxes/{id}`, `/mailboxes/{id}/delete`, `/mailboxes/{id}/access` (`userId`, `read`, `write`, `sendAs`); `/aliases`, `/aliases/{id}`, `/aliases/{id}/delete`; `/users`, `/users/{id}`; `/settings` (with its `version`). No endpoint returns senders, subjects or content.

## Refusal codes

Every refused `/api/admin` request answers with its HTTP status and a JSON body holding only `code` (`invalid_template` adds a position and the two `*_template_variable` codes a variable name), for example `{"code":"dns_record_missing"}`. No server text is returned. Codes are stable; clients choose their own wording and should fall back on the status for a code they do not know. Answers produced by the edge proxy (its own 429, 413 or 5xx) carry no code.

| Code | Status | Meaning |
|---|---|---|
| `invalid_request` | 400, 415 | Malformed or invalid input, or a request refused before a specific rule applied |
| `csrf_invalid` | 400 | X-CSRF-TOKEN missing or not valid for this session |
| `password_rejected` | 400 | Current password wrong, or new or temporary password outside the rules |
| `domain_not_allowed` | 400 | The name is not an admissible domain |
| `sender_address_invalid` | 400, 409 | Not a valid address, or not at the selected domain |
| `invalid_credentials` | 401 | Sign-in failed |
| `mfa_required` | 401 | Password accepted; send the second-factor code |
| `mfa_invalid` | 401, 400 | Wrong, used or unreadable code: 401 at sign-in, 400 when a signed-in administrator confirms an action |
| `subscription_inactive` | 409 | Sending a test while the organization's [Marketplace subscription](marketplace.md) is not active |
| `service_archived` | 409 | Adding to, or sending a test from, an archived service |
| `unauthorized` | 401 | No valid session |
| `forbidden` | 403 | The signed-in administrator may not do this, including before the initial password is replaced or the second factor exists |
| `not_found` | 404 | Unknown, foreign or retired item, or unknown route |
| `feature_disabled` | 404, 409 | 404: DKIM administration is switched off on this server; 409: no relay credential key is configured |
| `method_not_allowed` | 405 | Wrong method |
| `already_exists` | 409 | Duplicate name, username, sender or group member |
| `conflict` | 409 | The current state does not allow the operation |
| `version_conflict` | 409 | The item changed after it was read; reload |
| `limit_reached` | 409 | A tenant or domain limit is full |
| `domain_not_verified` | 409 | The operation needs a currently verified, enabled domain |
| `domain_unavailable` | 409 | The domain is disabled or cannot be claimed; the answer does not say which |
| `last_administrator` | 409 | The last enabled or a protected administrator cannot be disabled |
| `request_too_large` | 413 | Body over the limit |
| `relay_required` | 400 | The own relay was selected without its settings |
| `relay_password_required` | 400 | Host, port, security or username changed, or no password is saved |
| `relay_host_invalid` | 400 | Not a host name or IP address |
| `relay_address_not_allowed` | 400 | The relay resolves to an address that is not allowed |
| `relay_port_not_allowed` | 400 | An own relay uses port 465, 587 or 2525 |
| `return_path_unavailable` | 400 | The aligned return path needs the platform bounce host |
| `direct_unavailable` | 400 | Direct delivery does not exist yet |
| `transport_not_allowed` | 403 | The platform administrator does not allow this option |
| `invalid_template` | 400 | A [template](email-templates.md) draft breaks a rule; the body also has `part`, `line`, `column` and `reason` |
| `invalid_template_variables` | 400 | Example values break a shape or size bound |
| `missing_template_variable`, `invalid_template_variable` | 400 | Preview or test send: `variable` names the value that is missing or does not fit its position |
| `invalid_rendered_subject`, `template_rendered_too_large`, `template_rendered_empty` | 400 | Preview or test send: the result is not a valid message |
| `template_sender_not_allowed` | 403 | The template may not be sent from this sender |
| `template_unavailable` | 409 | The template is archived or the version is retired |
| `idempotency_conflict` | 409 | The test `requestId` was already used for other content |
| `dns_record_missing` | 422 | The expected TXT record was not found |
| `dns_account_credential` | 400 | The credential opens the whole provider account (Cloudflare Global API Key) |
| `dns_zone_unrelated` | 400 | The zone contains none of the organization's domains, or not this one |
| `dns_zone_not_assigned` | 403 | The platform administrator has not assigned this zone to the organization |
| `dns_apply_blocked` | 409 | The preview cannot be applied (see its `blocked`) |
| `dns_connection_unusable` | 409 | The connection is revoked, its access check fails or its secret cannot be read |
| `dns_plan_expired` | 409 | The preview is older than ten minutes |
| `dns_not_reversible` | 409 | The operation cannot be undone |
| `dns_provider_unavailable` | 503 | The provider did not answer; nothing changed |
| `throttled` | 429 | Too many attempts; see Retry-After |
| `unexpected` | 500+ | Server error |
| `dns_unavailable` | 503 | DNS could not be reached; nothing changed |
| `mail_address_invalid` | 400 | Not a usable mailbox or alias name |
| `mail_address_reserved` | 409 | Deleted less than 30 days ago; confirm to reuse it |
| `mail_domain_in_use` | 409 | The domain has mailboxes or aliases and cannot be released |
| `mail_host_missing` | 409 | `MailPlatform:MxHostName` is not set |
| `mail_mailbox_held` | 409 | The mailbox is on hold |
| `mail_mailbox_in_use` | 409 | The mailbox answers postmaster or is the catch-all |
| `mail_mx_not_ready` | 409 | The MX records do not name only this platform |
| `mail_postmaster_required` | 400 | Choose the mailbox that answers postmaster |

## Identifiers and proof expiry

The portal shows organization, domain, sender, sender group and API key identifiers in full with a copy control; applications need the sender identifier to send. Domain reads include `verifiedUntil` (null when there is no current proof) and DKIM key reads include `publicationVerifiedUntil`; both are shown by the portal. Copying uses the browser clipboard, which needs HTTPS or a loopback origin; otherwise the text stays selectable.
