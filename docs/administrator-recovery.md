# Offline administrator recovery (specification 012)

Use this when nobody can reset the account from the portal, for example when the platform administrator's password, or authenticator and recovery codes, are lost, or when the Data Protection key ring is lost. It needs operator access to the configuration and the **schema owner** database connection. No mail is sent, no HTTP route and no runtime database role can do it (ADR 0257).

It changes one account: sets the temporary password, forces its replacement at next sign-in, enables the account, ends its sessions, forgets its known browsers, removes its second factor and recovery codes, clears its sign-in throttling and records `administrator.recovered` in the audit feed of its organization. A suspended organization is refused; reactivate it first.

## Settings

| Setting | Value |
|---|---|
| `ConnectionStrings__Postgres` | Schema owner connection with explicit Search Path, as for [offline initialization](database-runtime.md#1-initialize-offline) |
| `Administration__Recovery__Username` | Exact, case-sensitive user name |
| `Administration__Recovery__TenantId` | Organization ID; leave unset for the platform administrator |
| `Administration__Recovery__TemporaryPassword` | Unique generated secret, 20–128 characters |

The application must be the same build as the database schema; the command never migrates. It takes exactly one argument, `--reset-administrator`, opens no listener, prints the organization and administrator IDs on success and exits with code 1 otherwise. A failure message does not say why: check the settings, the organization state and the schema version. The serving application can stay up.

Never add these settings to the serving host: it refuses to start with a recovery password configured.

## Docker

Write the settings to a private file readable only by the operator, so secrets stay out of the command line and shell history:

```sh
docker run --rm --network <database network> --env-file /private/recovery.env \
  <reviewed application image> --reset-administrator
```

Then delete the file. Deliver the temporary password securely; the administrator signs in, replaces it and enrols a second factor. Do this promptly: until then the temporary password is the only proof. If it was the platform administrator, keep the organization ID field of the sign-in form empty.

## Azure

Run the same image once as a job (on the [Azure installation](azure-install.md), a Kubernetes Job in the `rystem` namespace) with the argument `--reset-administrator`, with the settings above and the owner identity or connection that the database jobs use. Remove the job and its secrets after the run. The chart does not provide this job yet, and the namespace denies network traffic by default, so it also needs a network policy that lets it reach the database. No Azure run has been performed.
