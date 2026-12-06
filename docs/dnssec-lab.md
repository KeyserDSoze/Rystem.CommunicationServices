# DNSSEC integration laboratory

The dedicated dnssec CI job installs BIND utilities and Unbound on a disposable Ubuntu runner, signs an ephemeral local zone and starts both servers on loopback. Test traffic does not require public DNS. The trust anchor is the fixture's own DNSKEY, not the public root.

Run on a disposable Ubuntu environment with .NET 11, sudo and the packages bind9, bind9-utils, dnsutils and unbound:

```sh
bash tools/dnssec/run-lab.sh
```

The script uses ports 15353 (authoritative) and 15354 (validating resolver); these must be free. It removes its temporary files and processes on exit, including generated private keys. It does not change installed daemon configuration or disable AppArmor. The CI package-install step is intended for a fresh runner only.

Acceptance: valid signed TXT in normal and strict modes, authenticated NXDOMAIN in strict mode, and rejection of a deliberately tampered signed TXT in both modes. A diagnostic CD query demonstrates the altered data exists, rather than passing due to an absent record. Do not use CD or permissive validation in production.

## Deployment release gate (#44)

From the actual application network namespace, verify a known valid signed record, authenticated negative response, and known bogus signed record; the latter must yield SERVFAIL or equivalent failure, not successful proof. Confirm correct root trust anchor lifecycle, no private split-horizon override for public ownership queries, UDP/TCP only to approved recursive endpoints, failure of direct alternate resolver queries, and bounded load/telemetry at expected replica count. Record configuration version, test date, environment and evidence without tenant TXT secrets or credentials. Verify separately for Docker/on-prem and Azure. This lab does not provision or validate those environments. See ADR 0019.

The lab now also exercises the DNS acceptance probe, including a reachable alternate negative control, and uploads JSON reports. See [deployment acceptance](dns-deployment-acceptance.md) and ADR 0020. A closed loopback port is not a firewall test.
