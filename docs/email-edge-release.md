# Offline review of public email edge candidate

Issue #257, ADR 0228. Before adding any public HTTPS network boundary, independently approve the real DNS ownership, exact public hostname, private upstream API name, dedicated CA trust, route/rate admission and network controls. A publicly registrable hostname is required for public ACME; the syntax check is not a DNS or public-suffix registration check.

Prepare the dedicated email edge context with `prepare_email_edge_image.py` and stage the externally issued certificate generation using the existing `stage_tls_generation.py` workflow. Use separate edge and upstream CA bundles; the externally issued certificate must be a non-CA TLS server leaf with exactly one DNS SAN matching the intended origin, no wildcard. Use an approved ACME DNS-01 client with staging first. No automated DNS changes or issuance here.

```sh
python3 tools/containers/review_email_edge_release.py \
  --context /private/email-context --tls-dir /private/generations/email-next \
  --edge-trust /private/public-ca.pem --host mail.example.org \
  --upstream rystem-lab-emailapi --nginx-image nginx@sha256:<base-digest> \
  --edge-image-digest sha256:<reviewed-built-edge-digest>
```

This re-renders the exact expected Azure email-only NGINX configuration (upstream port 10443, TLS name email-api.internal), checks all context files and canonical receipt, then checks the staged TLS chain, exact SAN, key, expiry and distinct trust anchor certificate sets. The supplied final image digest is checked for syntax only, not provenance or correspondence to the context. The certificate check requires operator-reviewed disjoint issuing authorities; different CA certificates alone do not prove independent keys or custody. Use quiescent protected paths. No private key values are printed or copied into the image context. No DNS resolution, image pull, public endpoint, credential upload, relay or deployment occurs. Use independently verified build provenance, live private TLS/route acceptance, DNS ownership and network review before considering public ingress. No validation tag initiated.
