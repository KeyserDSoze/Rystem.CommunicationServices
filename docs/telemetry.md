# Aggregate operational telemetry

Issue #177 (ADR 0148), #165 and #175. Optional metrics-only OpenTelemetry OTLP exporter in the application host. Disabled by default; enable only with a reviewed private collector:

```text
Telemetry__MetricsEnabled=true
Telemetry__MetricsEndpoint=https://private-collector.example:4318/v1/metrics
```

Only the three explicitly authored meters, Rystem.CommunicationServices.PublicEmail, Rystem.CommunicationServices.Workers and, for the processes that serve the public API, Rystem.CommunicationServices.ContentFilter (`rystem.email.content_filter.checks`, tagged only with `outcome`: [content filtering](content-filtering.md)), are selected. Counts, duration and active work have fixed low-cardinality labels; no request paths, message/tenant identifiers, addresses, payloads, exception details, traces or logs. Exemplars disabled. Resource attributes are fixed service name and ephemeral random process instance ID (not a tenant ID); SDK may add its own implementation/version metadata. No runtime, HTTP, SQL or automatic instrumentation. Every export interval is 60 seconds with a five-second timeout; no public endpoint or persistent export spool. No ambient OTEL_* overrides, cookies, proxy, redirects or credential headers. TLS uses normal system trust; provision network access control and a private collector independently. The exporter is not used by offline initialization or recovery commands because hosted services are not started.

Endpoint validation does not establish collector availability, private DNS or egress isolation. Do not configure arbitrary internet endpoints. No logs/traces export, Grafana dashboard, actual collector integration or cloud provisioning yet. Test unit configuration and verify live OTLP payload/resource allowlists before release.

## Private metrics collector candidate (#250)

Prepare a reviewed image context using:

```sh
python3 tools/containers/prepare_metrics_collector.py --output /private/new-metrics-context --collector-image otel/opentelemetry-collector-contrib@sha256:<reviewed-digest>
```

The generated non-root collector configuration accepts only an OTLP HTTP metrics pipeline over TLS at 4318. Mount server.crt and server.key externally at /tls with the appropriate private permissions for UID 10001. The receiver has a 256 KiB request bound, timeouts and memory limiter (review container limit separately). OTTL filters check authored meter/name/profile and known operation/worker/outcome values; transforms restrict resource and datapoint keys. Prometheus exposes metrics only on loopback 8889 with five-minute expiry. No external exporter or persistence is configured. A separately approved scraper sharing the collector network namespace would be required; do not publish the scrape port. Collector self-telemetry and error logs are not the application's aggregate metrics pipeline.

The collector is a private acceptance candidate for trusted Rystem publishers, not a general untrusted OTLP service. Server TLS alone provides no client authentication; restrict connectivity and independently validate the pinned distribution, exact OTTL schema, actual metrics, labels, scope metadata, exemplars, resource cardinality and error handling before real use. Do not feed real message data or unknown publishers to it. Verify the image using the collector's configuration validation command in an isolated lab with synthetic TLS material before enabling application export. No collector run, image publication, Azure Monitor integration, test or tag. See ADR 0221.

## Dedicated collector CA trust (#251)

Optional `Telemetry__MetricsCaBase64` is the canonical base64 DER of one reviewed self-issued private CA certificate (public certificate, not a PFX/key). The root must have CA basic constraints, certificate-signing usage, current validity and at least seven days remaining. Only this metrics client's TLS chain policy changes: exclusive custom root, normal hostname validation, server-auth EKU policy, TLS 1.2/1.3 and no automatic AIA downloads. Default configuration still uses system trust. Private CA mode deliberately does not retrieve revocation data; independently control short-lived leaf issuance, root rotation and emergency shutdown. Do not use this option to bypass a name mismatch or trust an arbitrary leaf. No global root-store installation. Synthetic tests prepared, actual TLS handshake and root rollover acceptance pending. See ADR 0222.

## Explicit publisher mTLS credential (#255)

Optional `Telemetry__ClientPfxBase64` and `Telemetry__ClientPfxPassword` must be supplied together from protected runtime secret configuration, with an explicit `Telemetry__MetricsCaBase64` private server trust anchor. The client certificate must contain its RSA private key (2048 bits minimum), non-CA basic constraints, digital-signature usage, client-auth EKU and more than seven days of validity. Load a bounded canonical PKCS#12 using ephemeral key storage; decoded bytes are zeroed and no global certificate store or ambient client certificates are configured. The collector must independently require a dedicated client CA and verify the leaf chain; the local loader does not establish client issuance or server-side acceptance. Use directly issued leaves with separate server/client CA custody and a different publisher credential per workload. Rotation requires restarting the configured exporter. No fallback to anonymous client credentials when only one configured field is present. Neither production issuance nor TLS handshake tests have been executed. See ADR 0226.

## Managed collector mutual TLS (#256)

Build the collector context with `--azure-secret-volume --mutual-tls` to require client certificates using `/tls/client-ca` (local layout `/tls/client-ca.crt`). In Terraform set `metrics_collector.client_ca` to a separate version-pinned public client-CA secret reference, and configure `metrics_publisher_credentials` with one PFX/password reference pair per selected `aggregate_telemetry.profiles`. Every pair has a separate scoped managed identity; distinct names are enforced against other runtime secrets. The collector can be created with mTLS and no publishers. A legacy two-file collector remains an explicitly non-mTLS candidate. A reviewed image digest must match the selected TLS configuration; Terraform cannot prove that the baked collector config matches it. The client CA authenticates a credential issued by that CA, not the payload's asserted profile label. Use a dedicated issuing CA and independently review network access, issuance, profile authorization and rotation; do not treat it as tenant isolation. No image build, handshake, deployment or tag. See ADR 0227 and https://opentelemetry.io/docs/collector/configuration/ .
