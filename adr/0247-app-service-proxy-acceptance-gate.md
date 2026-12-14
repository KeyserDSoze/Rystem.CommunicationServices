# ADR 0247 — App Service proxy acceptance and operational gate

Issue #276. Add explicit ProxyCheck mode to offline candidate review and bounded HTTPS acceptance; exact boolean readiness and absent admin/email routes, independent of DB or key ring. Document negative header/host/peer checks, platform-path evidence, restart stability, private network verification and independent database/ring acceptance before a future operational mode. A positive diagnostic cannot authenticate the platform or prove header sanitization. Existing operational HTTPS policy unchanged. No live probes, tests or tag.
