# DNS deployment acceptance

Use the probe only on operator-controlled test endpoints, from the actual application network namespace, with Python 3 and the distro dig executable (/usr/bin or /bin). It performs ten sequential bounded TXT queries (five over UDP, five over TCP). It does not change firewall rules or provision resources.

## Prepare a reviewed configuration

Example template (documentation-only addresses and names; replace every endpoint/name/value with your own known fixtures):

```json
{
  "environment": "onprem",
  "approved": {"address": "192.0.2.10", "port": 53},
  "alternate": {"address": "192.0.2.20", "port": 53},
  "signed": {"name": "signed.example.net.", "value": "signed-proof"},
  "negative": "absent.example.net.",
  "bogus": "bogus.example.net.",
  "canary": {"name": "view.example.net.", "value": "public-view"}
}
```

Allowed environment labels: lab, onprem, azure-app-service, azure-container-apps. Use absolute ASCII/IDNA names with trailing dots, and distinct endpoints (distinct IPs outside the lab). The signed and negative names must belong to a known public DNSSEC-signed zone with valid signatures and authenticated denial. The bogus name must be deliberately invalid and known to serve data; independently verify its bogus signature status. Use an expected public-view TXT record for the canary, compare it with a trusted independent public reference and investigate discrepancies. Use simple nonsecret ASCII single-segment values; never include tenant verification tokens or credentials. Verify the alternate endpoint is responding in a reference network, and that policy should deny it in the application network.

Run from repository root with the approved config mounted or copied into the relevant namespace:

```sh
python3 tools/dnssec/dns_acceptance.py --config acceptance.json --report acceptance-report.json
```

The report must not exist yet. Exit 0 means all observations matched; 1 means at least one check failed; 2 means invalid config/report error. The report excludes TXT values and raw responses, but contains endpoint addresses, timestamps and configuration digest; retain it as internal operational evidence. Keep the reviewed configuration separately. A DNS response of REFUSED from the alternate is a failure, because a response proves connectivity. A timeout/no-server result is only an observation, not proof of firewall enforcement. Process execution errors are failures.

## Required deployment evidence (#44)

For each Docker/on-prem and Azure deployment, record the application revision, environment, resolver version and configuration, public root trust anchor lifecycle, public-only resolution policy, approved UDP/TCP egress and independently confirmed denial to a live alternate, probe report, representative canaries and load/packet/concurrency/telemetry observations across expected replica count. Inspect actual network/firewall configuration and confirm no alternate DNS path (including IPv6 where supported). Do not use the test lab as production proof. The CI lab uses an unused loopback port as its passing alternate and a reachable authoritative server as its failing negative control. It does not validate deployment network rules or public DNSSEC root trust. Production release remains blocked until #44 is completed. See ADR 0020.
