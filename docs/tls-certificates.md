# TLS certificates of the mail hosts

A mail host takes its certificate from files the operator provides ([specification 006](../specs/006-tls-acme/spec.md), phase 3). Today the only listener that uses them is the [bounce listener](bounce-listener.md), for `STARTTLS`. Automatic issuance and renewal (ACME) is not built.

This is not the DKIM key: DKIM keys are managed in the portal. The portal's own HTTPS certificate is separate too ([admin TLS renewal](admin-tls-renewal.md)).

## Settings

```text
Certificates__Enabled=true
Certificates__ReloadSeconds=60
Certificates__Hosts__0__HostName=mx.example.net
Certificates__Hosts__0__Usages=Mx
Certificates__Hosts__0__DefaultFor=Mx
Certificates__Hosts__0__CertificatePath=/certificates/mx/fullchain.pem
Certificates__Hosts__0__KeyPath=/certificates/mx/privkey.pem
Certificates__Hosts__0__KeyPasswordPath=/certificates/mx/key-password   # only for an encrypted key
```

| Setting | Meaning |
|---|---|
| `Certificates__Enabled` | Off by default. |
| `Certificates__ReloadSeconds` | How often the files are read again, 1–3600, default 60. |
| `...__HostName` | The exact name in the certificate. Each name is listed once. |
| `...__Usages` | `Mx` for the bounce listener. `Web`, `Submission` and `Imap` are accepted for later listeners. |
| `...__DefaultFor` | The usages for which this host also answers a client that names no host or an unknown one. Many sending servers send no name: set it for `Mx`. One default per usage. |
| `...__CertificatePath`, `...__KeyPath` | Absolute paths. |

## The files

- PEM. The certificate file holds the server certificate first, then the intermediates.
- Checked before use: the key matches, the name is in the subject alternative names (no wildcard matching), usage includes server authentication, it is not a CA certificate, it is currently valid, the key is RSA 2048 or more, or ECDSA P-256 or P-384, and each certificate of the file signed the one before it.
- Readable by the container user (UID 1654), and by nobody who does not need it: keep the key mode 0600 in a folder owned by that UID and mount the folder read-only.
- A symbolic link is followed only while its target stays inside the folder of the configured path, which covers Kubernetes secret mounts. Certbot's `live/` links point outside their folder and are refused: copy the files.

## Replacing a certificate

Replace the files (write new ones beside them and rename over), without a restart. The host picks them up within `ReloadSeconds`. A replacement that fails a check is not used: **the last good certificate stays**, the reason is logged once (host name and a fixed code such as `expired` or `key_mismatch`), and there is never a fallback to plaintext or to another certificate. After a restart there is no last good certificate, so check the log after every replacement.

Nothing watches expiry yet: schedule that yourself.

## From the existing tools

`tools/containers/stage_tls_generation.py` and the Certbot hook ([admin TLS renewal](admin-tls-renewal.md#verified-staging-of-an-externally-renewed-certificate-241)) produce a verified `edge.crt` and `edge.key`. Copy them to the listener's folder, owned by UID 1654. An ACME client that uses the DNS-01 challenge needs no port 80 on the mail server.
