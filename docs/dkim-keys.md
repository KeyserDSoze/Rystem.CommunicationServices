# DKIM keys — cryptographic foundation

The infrastructure primitive DkimKeyProtector generates RSA 2048 keys and protects PKCS#8 private material with AES-256-GCM. It requires an operator-provided 32-byte random wrapping key and a versioned key identifier. It is not yet exposed via HTTP or configured at runtime.

Public material contains the immutable identity, RSA public key, selector and exact DNS owner/value. Example (placeholder only, not a usable key):

```text
s<key-id-hex>._domainkey.mail.example.net
v=DKIM1; k=rsa; h=sha256; p=<base64 DER RSA public key>
```

Publish the returned segments as strings in a single TXT RR, not multiple records; each generated segment is at most 255 ASCII octets. The public encoding follows RFC 6376 section 3.6.1; independent MIME verifier interoperability remains a release requirement. The selector is derived from the immutable key UUID. The owner name must fit DNS length constraints; long registered names can be ineligible for this selector format.

The protected envelope authenticates tenant/domain/key identity and canonical public key, wrapping key identifier and format. Opening requires the expected trusted context and the correct wrapping key; altered ciphertext, wrong context or wrong key fail closed. JSON excludes the encrypted envelope. The eventual admin API must return only public metadata; never return the envelope, private key or wrapping key. The wrapping secret must be supplied by a trusted secret provider outside PostgreSQL, never a hard-coded default. The current component copies the wrapping key and clears that copy on disposal; callers own the input and returned RSA handles. Do not log them. This is not a substitute for runtime isolation, key custody or secure backups.

No schema migration or API in #49. #50 implements pending key persistence, tenant authorization, audit and bounded creation. #51 implements selector verification, activation/rotation/revocation, interoperable MIME signing and dispatch checks. #10 covers deployment secret management and backup/restore. Key generation is not permission to send. See ADR 0022.
