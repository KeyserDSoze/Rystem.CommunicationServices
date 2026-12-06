# ADR 0019 — Cryptographic DNSSEC integration laboratory

Status: accepted (#43, parent #42). Actual deployed resolver and egress acceptance remains #44.

The existing DNS adapter relies on a trusted recursive validator, not local signature verification (ADR 0015). Add a dedicated DNSSEC CI job using BIND as an authoritative server and Unbound as recursive validator. Generate ephemeral ECDSAP256SHA256 KSK/ZSK keys and a signed .test zone. Deliberately change a TXT RR after signing without replacing its RRSIG. Check that the authoritative server serves the altered record and that a checking-disabled diagnostic query can see it. Unbound must have val-permissive-mode disabled and harden-dnssec-stripped enabled. A zone-local DNSKEY trust anchor keeps the test independent of public DNS for its queries; it does not test the public root chain.

The real application DnsDomainResolver must accept the signed TXT, accept authenticated denial in strict AD mode and reject the tampered TXT in normal and strict modes. The negative control uses a deliberately permissive test resolver and must fail the tampered-data test; that configuration is never a deployment recommendation. Dedicated CI runs both xUnit tests with DNSSEC_LAB_PORT set; ordinary backend tests explicitly skip these two lab-only cases. Existing protocol tests cover UDP truncation/TCP fallback.

Use loopback high ports, ephemeral keys and cleanup on exit. Package-approved temporary state paths retain host AppArmor confinement. The fixture is for disposable Linux CI runners only, not a production resolver or installation script. The CI package installation uses the runner's distro repositories. No schema or runtime API changes.

Before production, #44 requires evidence from actual Docker/on-prem and Azure environments: public-only recursive resolution without private overrides, root trust anchor and bogus signature rejection, approved UDP/TCP egress and alternate resolver denial, load and observability. Neither a lab pass nor an AD flag proves trusted deployment transport or network policy. Keep periodic refresh opt-in and do not release until these gates are satisfied.

Update (#45): ADR 0020 adds the reusable deployment probe and CI evidence reports. Actual deployment remains #44.
