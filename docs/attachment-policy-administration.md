# Attachment and scan policy

Each organization decides how many files its applications may attach, how large they may be and whether they are checked for viruses (specification 001, US-001-04; [ADR 0282](../adr/0282-attachments.md)). The portal section is *Attachments*; the API is below.

| Setting | Default | Range |
| --- | --- | --- |
| `malwareScan` | `required` | `required`, `off` |
| `maxAttachmentsPerMessage` | 20 | 0–20; 0 turns attachments off |
| `maxBytesPerAttachment` | 52,428,800 | 1 – `maxTotalBytesPerMessage` |
| `maxTotalBytesPerMessage` | 52,428,800 | 1–52,428,800 |

Sizes are of the decoded files. An organization only lowers the platform ceilings.

## API

Tenant administrator session, completed password change and second factor, CSRF on `POST`. Answers are never cached.

`GET /api/admin/email/attachment-policy` returns the four settings, `version` (0 while nothing was saved), `ceilings` (`maxAttachmentsPerMessage`, `maxBytesPerMessage`), `attachmentsConfigured` and `scannerConfigured`. The last two say only whether the deployment turned attachments on and set a scanner.

`POST /api/admin/email/attachment-policy` takes the four settings and `expectedVersion`, all of them. `204` on success, `400 invalid_request` for a value outside its range or an unknown member, `409 version_conflict` when the policy changed since it was read.

## When it applies

The policy in force is applied to every upload and every send. Lowering a limit does not change messages already accepted. Changing `off` to `required` refuses new messages that refer to files uploaded without a check (`attachment_scan_required`), and files of queued messages are checked before they are handed over.

Every change is recorded in `email_attachment_policy_audit` with the administrator, the version and the values.
