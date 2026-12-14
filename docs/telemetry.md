# Aggregate operational telemetry

Issue #177 (ADR 0148), #165 and #175. Optional metrics-only OpenTelemetry OTLP exporter in the application host. Disabled by default; enable only with a reviewed private collector:

```text
Telemetry__MetricsEnabled=true
Telemetry__MetricsEndpoint=https://private-collector.example:4318/v1/metrics
```

Only the two explicitly authored meters, Rystem.CommunicationServices.PublicEmail and Rystem.CommunicationServices.Workers, are selected. Counts, duration and active work have fixed low-cardinality labels; no request paths, message/tenant identifiers, addresses, payloads, exception details, traces or logs. Exemplars disabled. Resource attributes are fixed service name and ephemeral random process instance ID (not a tenant ID); SDK may add its own implementation/version metadata. No runtime, HTTP, SQL or automatic instrumentation. Every export interval is 60 seconds with a five-second timeout; no public endpoint or persistent export spool. No ambient OTEL_* overrides, cookies, proxy, redirects or credential headers. TLS uses normal system trust; provision network access control and a private collector independently. The exporter is not used by offline initialization or recovery commands because hosted services are not started.

Endpoint validation does not establish collector availability, private DNS or egress isolation. Do not configure arbitrary internet endpoints. No logs/traces export, Grafana dashboard, actual collector integration or cloud provisioning yet. Test unit configuration and verify live OTLP payload/resource allowlists before release.
