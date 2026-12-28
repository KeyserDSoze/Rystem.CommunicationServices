# Mailboxes

Mailboxes receive mail for your verified domains: a person's mailbox, a shared one, aliases that deliver to several mailboxes and a catch-all for everything else. Design: [specification 008](../specs/008-mailboxes/spec.md), [ADR 0270](../adr/0270-mailboxes-and-inbound-full-mode.md). The mail server that receives is described in [inbound mail](inbound-smtp.md).

**Messages are read with a mail program** over [IMAP](imap.md), and sent from it over [SMTP submission](mail-submission.md); see [mail programs](mail-authentication.md). There is no webmail or mailbox API. No step here has been run with a real provider. Everything is off by default.

## Set up receiving

1. Verify the domain in **Domains** as for sending.
2. In **Email receiving → Mailboxes**, create the mailbox that will answer `postmaster@` (for example `info`).
3. In **Receiving domains**, turn receiving on and choose that mailbox.
4. Publish the `MX` record shown (`10 <name of your mail server>`) in **DNS records**. It must be the only `MX` of the domain: remove the others. Mail then stops arriving at your previous provider.
5. Press **Check the MX record**. The domain becomes *Receiving*.

Then add what you need:

| Section | What it does |
|---|---|
| Mailboxes | `user` (one owner) or `shared`. Limits, a legal hold, extra age-based retention, who may read, change or send. |
| Aliases | One address that delivers to 1–100 mailboxes of your organization. No forwarding outside, no alias of an alias. |
| Mail users | The people who own mailboxes, and their [app passwords](mail-authentication.md). |
| Settings | Virus check, largest message, allowed and blocked senders, default limits, retention, accepted messages per minute. |
| Receiving domains | On and off, catch-all. |

Rules that may surprise:

- `name+anything@` reaches `name@` when no address matches exactly.
- A deleted address is not given to someone else for 30 days unless you say so; mail for it is refused.
- A domain with mailboxes or aliases cannot be released.
- Every new mailbox has Inbox, Drafts, Sent, Trash, Junk and Archive.
- Administrators see counts and a delivery log (time, size, check results), never senders, subjects or content.

## Retention and deletion

Maintenance (every 5 minutes) removes: messages that have been in Trash or Junk for 30 days (configurable); messages older than the age retention, when one is set; mailboxes deleted 30 days ago; stored content nobody refers to for 7 days. A mailbox on hold is never purged. A deleted mailbox cannot yet be restored from the portal.

## Configuration

Portal and administration API (the `Applications` host):

| Setting | Meaning | Default |
|---|---|---|
| `Mail__Enabled` | Shows the mail sections and `/api/admin/mail`. | `false` |
| `MailPlatform__MxHostName` | The name of the receiving server, shown in the `MX` record. | — |
| `Mail__MaintenanceEnabled` | Runs retention and content removal in this process. Needs the two settings below. | `false` |
| `ConnectionStrings__PostgresMailMaintenance` | Login `rystem_mail_maintenance`. | — |
| `ContentStorage__*` | The same values as the receiving server. Needed for maintenance and to create [app passwords](mail-authentication.md), whose user is told by a message in their mailbox. With `Local` storage the folder is mounted as in `deploy/compose.content.yml`. | — |

`ConnectionStrings:PostgresMailAccess` (login `rystem_mail_access`) is used by the [IMAP host](imap.md). Mail settings are accepted only by the administration profile; other runtime profiles refuse them.

### Content storage

Message bytes are encrypted by the process before they are written, and read back with length and digest checks. The files of [attachments](public-email-api.md#attachments) are kept in the same storage under the same keys, with or without mailboxes.

| Setting | Meaning |
|---|---|
| `ContentStorage__Mode` | `Local`, `AzureManagedIdentity` or `S3Compatible` ([content storage](content-storage.md)). |
| `ContentStorage__Local__Path` | Absolute folder, the same volume for every process that handles mail, writable by UID 1654. |
| `ContentStorage__Local__AllowInProduction` | `true` accepts one server and one backed-up volume. Required for `Local` in production. |
| `ContentStorage__Azure__ContainerUri` | HTTPS address of a private Blob container. |
| `ContentStorage__Azure__ManagedIdentityClientId` | A user-assigned identity; without it the system identity. It needs *Storage Blob Data Contributor* on the container only. |
| `ContentStorage__Encryption__ActiveKeyId` | Key for new content. |
| `ContentStorage__Encryption__Keys__<id>` | 32 random bytes in base64 (`openssl rand -base64 32`). |

To rotate, add a key and make it active; keep every old key as long as content written with it exists. **A lost key means lost mail.** Keep the keys outside the database and the storage, and back them up.

### Virus scanner

| Setting | Meaning | Default |
|---|---|---|
| `ContentScanner__Clamd__Host` / `__Port` | clamd over TCP, on a private network only (the protocol has no authentication). | — / `3310` |
| `ContentScanner__Clamd__SocketPath` | Or a Unix socket. | — |
| `ContentScanner__Clamd__TimeoutSeconds` | For one scan. | 60 |

Set in `clamd.conf`:

```text
StreamMaxLength 80M
MaxFileSize 80M
MaxScanSize 200M
AlertExceedsMax yes
```

Without `AlertExceedsMax`, clamd can report a file too large to inspect as clean. The platform does not check these values. An organization requires the check unless it turns it off in **Settings**; while the scanner is missing or failing, its mail is deferred (`451`), and senders retry for a few days before giving up.

## Database

`provision.sh prepare` creates `pg_trgm` (on Azure, add it to the allowed extensions first; the [Azure installation](azure-install.md#mail-server-optional) does) and the roles `rystem_mail_access` and `rystem_mail_maintenance`, which need `RYSTEM_MAIL_ACCESS_PASSWORD` and `RYSTEM_MAIL_MAINTENANCE_PASSWORD`. See [database roles](database-runtime.md#schema-63-mailboxes-and-full-inbound-mail-adr-0270).

## Upgrade from schema 62

1. Back up, stop the services.
2. Set the two new password variables for `provision.sh`; on a managed server allow `pg_trgm`.
3. `provision.sh prepare`, migrate with the new `Applications` image, `provision.sh grant`. Keep `RYSTEM_INBOUND_MAIL` unset unless the listener runs in `Mx__Mode=Full`.
4. Start the new images. Nothing changes until `Mail__Enabled`, `Mail__MaintenanceEnabled` or `Mx__Mode=Full` is set.

Data is not changed: verified domains get the time of their last proof. There is no schema downgrade; restore the backup to go back.

## Backup

Back up the database, the content store and the encryption keys together. Restore the database first, then the content of the same or a later time: content written after the database backup is unreferenced and removed by maintenance only if its row exists, and content missing from an older copy cannot be read. A restore has not been rehearsed.

## Limits

10,000 mailboxes and 10,000 aliases per organization; default 10 GiB and 1,000,000 messages per mailbox; 500 folders, 10 levels; 32 keywords per message; search text of 256 KiB per message. Performance with large mailboxes has not been measured.
