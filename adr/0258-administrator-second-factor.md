# ADR 0258 — Every administrator has a second factor

Status: accepted for 012-FR-005–009 (schema 45). Extends ADR 0004, ADR 0256 and ADR 0257.

## Context

A password was the only proof for an account that controls sending identities and API keys, and for the platform account that controls every organization.

## Decision

**Factor.** TOTP (RFC 6238) with SHA-1, six digits, thirty seconds and one step of clock drift, plus ten recovery codes of 80 random bits. `Totp` and `RecoveryCodes` in the domain layer have no dependencies.

**Storage.** The TOTP secret is encrypted with ASP.NET Data Protection, with the organization and account in the purpose, so a ciphertext copied to another account is unreadable. Recovery codes are stored as SHA-256 digests. `admin_mfa` and `admin_recovery_codes` have no runtime grants; the authentication role reaches them only through seven `SECURITY DEFINER` functions. A secret that cannot be read accepts nothing, recovery codes included, and logs a warning without identifiers.

**Single use.** A time step is accepted only if it is newer than the last accepted one, and a recovery code only while unused. Both are single conditional updates, so concurrent submissions of one code create one session.

**Restricted session.** A session records whether its sign-in proved a code. Without one it can read its own state, change the password, enrol after the initial password was replaced, and sign out; every other administrative route answers 403. Confirming an enrolment ends every session of the account and forgets every known browser. Only a sign-in with a code makes a browser known.

**No early disclosure.** The factor is looked up only after the password is verified. A wrong password answers `invalid_credentials` whether or not a factor exists, with or without a code.

**Limits.** With a correct password:

| Browser | Code attempts |
|---|---|
| Known for the account | its own five sign-ins a minute |
| Any other | five a minute for the whole account (`code:{account}`) |

In addition to the plan, ten wrong codes in a row stop code entry from unknown browsers for fifteen minutes, and each further wrong one stops it again, until a correct code. A minute window alone would allow about 7,000 guesses a day against three valid codes in a million. In-session confirmations share the account's password limit.

**Confirmation.** Replacing the authenticator and creating new recovery codes need the current password and a code. Resetting a colleague needs the actor's code and removes the colleague's factor. Offline recovery removes the factor too.

**Switch.** `Administration:RequireMfa` defaults to true. False is refused at startup outside Development and Testing.

## Consequences

- **Upgrade**: existing sessions become restricted and every administrator enrols at the next sign-in.
- Whoever signs in first with a password enrols the factor. Until an account has enrolled, its password is the only proof; replace temporary passwords promptly and check the `administrator.mfa_enrolled` events.
- Losing the Data Protection key ring makes every factor unreadable; and the accounts then need [offline recovery](../docs/administrator-recovery.md), because no colleague can sign in to reset them. Keep the ring persistent and backed up. A Production host with the default key ring logs a warning.
- Someone who knows a password can use up the account's code limits and delay sign-in from a new browser. Known browsers and offline recovery remain.
- Someone who holds both the password and a stolen known-browser cookie can guess five codes a minute with that cookie; the fifteen-minute stop does not apply to known browsers, so that an attacker cannot lock the owner out.
- The platform administrator is the only account that cannot be reset from the portal: losing authenticator and recovery codes needs offline recovery.

## Alternatives

Passkeys are stronger against phishing but need a fixed relying-party origin and a second method for recovery; they can be added beside TOTP. A hardware or SMS factor would add an external dependency.
