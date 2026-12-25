# IMAP

The `imap` role of `MailHost` serves mailboxes to mail programs over implicit TLS. Setup and accounts: [mail programs](mail-authentication.md).

## What is supported

IMAP4rev1 with `AUTHENTICATE PLAIN` and `LOGIN` (`SASL-IR`), `IDLE`, `NAMESPACE`, `UNSELECT`, `CHILDREN`, `UIDPLUS`, `MOVE`, `SPECIAL-USE`, `QUOTA`, `APPENDLIMIT`, `LITERAL-` and `ID`. Not provided: `IMAP4rev2`, `CONDSTORE`, `QRESYNC`, `ACL`, `SORT`, `THREAD`, `COMPRESS`.

- Every mailbox has Inbox, Drafts, Sent, Trash, Junk and Archive.
- Mailboxes shared with you appear as `Shared/<address>/…`, read-only when you may only read. `/` and `*` in an address are written `!2f` and `!2a`.
- A sent copy is kept by the mail program in Sent; the server does not add one.

## Limits of behaviour

- Copying or moving **between two mailboxes** is not one step: an interruption can leave copies in both.
- `INBOX` cannot be renamed.
- `SEARCH BODY` and `TEXT` look at the first 256 KiB of text; header searches at the first 64 KiB of headers. At most 10 text values per search, within a time budget.
- Opening a folder loads its message numbers and flags into memory. Very large folders have not been measured.
- A signed-in client that reads very slowly can keep its connection for hours.

## Settings

`MailHost__Role=imap`, `Imap__Enabled=true`, `MailPlatform__ImapHostName`, certificate usage `Imap`.

| Setting | Meaning | Default |
|---|---|---|
| `Imap__Port` | Implicit TLS. | 9930 |
| `Imap__HealthPort` | Private health port. | 8081 |
| `Imap__ListenAddress` | | all |
| `Imap__MaximumConnections` / `MaximumConnectionsPerSource` / `ConnectionsPerMinutePerSource` / `MaximumConnectionsPerPrincipal` | Per host. | 2000 / 50 / 300 / 30 |
| `Imap__LoginTimeoutSeconds` | Time to sign in. | 60 |
| `Imap__IdleTimeoutSeconds` | At least 1800 in production. | 1800 |
| `Imap__RevalidateSeconds` / `IdlePollSeconds` | | 30 / 30 |
| `Imap__TransferTimeoutSeconds` / `MinimumTransferBytesPerSecond` | Slowest upload accepted. | 60 / 16384 |
| `Imap__SearchTimeoutSeconds` | | 30 |
| `Imap__AuthenticationFailureDelayMilliseconds` | | 1000 |
| `Imap__MaximumAppendBytes` | | platform message limit |
| `Imap__MaximumUploadBytes` / `MaximumUploadBytesPerPrincipal` | Uploads held at once by the host and by one user; over it, `NO [LIMIT]`. | 384 MiB / 96 MiB |
| `Imap__DrainSeconds` / `BufferDirectory` | | 30 / temporary folder |
