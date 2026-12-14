# Container packaging and deployment preparation

The root-context multi-stage build provides two images; neither enables the public API, SMTP dispatch, DSN intake or collector automatically. They use the official .NET 11 ASP.NET runtime and its non-root application UID. For release builds, review and pin the SDK/runtime image digests via the Docker build arguments; the checked-in defaults are floating major/minor tags.

```sh
docker build -f deploy/Dockerfile --target application -t rystem-application:local .
docker build -f deploy/Dockerfile --target collector -t rystem-collector:local .
```

Local health-only smoke (no database or mail):
```sh
docker run --rm -p 127.0.0.1:8080:8080 \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m \
  -e Administration__Enabled=false rystem-application:local
```
`/api/health` is liveness only, not dependency readiness. CI runs `bash tools/containers/run-smoke.sh` with isolated disposable images and private directories.

## Runtime boundaries

- Provision PostgreSQL and DNS separately. Run schema initialization offline with the migration credential; never expose owner credentials to runtime. Follow database-runtime.md and public-email-api.md for the dedicated roles. Public API remains explicitly opt-in. Configure real HTTPS on Kestrel or a separately reviewed trusted proxy/TLS path; do not blindly trust Forwarded headers. The image's default HTTP port is for liveness/explicit deployment configuration, not a public HTTPS listener.
- Provision TLS certificate, ASP.NET Data Protection keys (persistent private storage shared only by the intended host replicas), DKIM wrapping secret, restricted connections and any DSN attestation secret outside the image. Do not bake them into build args or layers. The current host expects its existing configuration keys; a deployment secret provider must supply them. Do not publish PostgreSQL, private socket, relay or admin-only interfaces indiscriminately.
- Use read-only root filesystem, dropped capabilities, no-new-privileges and separate private writable mounts for data protection, spool, generation ledger, archive, capture and socket. Provision exact owner/modes and trusted ancestors. The collector and local intake must run with the same dedicated UID on the shared socket directory (0700, socket 0600). The collector's key is a separate 0600 file in a 0700 directory; it is not the DKIM wrapping key.
- Collector default entrypoint is the existing delivery pump. Supply the six existing positional arguments only after provisioning the socket/key/spool. For offline administration override the entrypoint with `/app/ledger-admin/PostfixLedgerAdmin`; collector inspection/staging/retirement commands use the default entrypoint. Stop delivery before offline operations. Network-none is suitable for offline admin and the Unix socket-only collector when shared mounts are established.
- The production relay must be separately authenticated, TLS-protected, outbound-only and correctly configured for controlled DSN return path, no open relay, protected capture and recipient provenance. The existing Postfix Dockerfile under tools/smtp is a disposable lab, **not** a production relay.

No secrets, deployment-specific compose topology, production relay, automatic capture, live public listener, Azure infrastructure or operational readiness is provisioned by this change. Validate real HTTPS, role guards, data protection, network restrictions, relay and DNS, retention and restore before exposing a deployment.

## Limited readiness (#150)

`GET /api/ready` returns only `{"ready":true}` (200) if administration is enabled and a bounded read of the runtime database schema version succeeds. Health-only mode, unavailable database or unsupported schema returns 503 with `{"ready":false}`; no-store, no diagnostics or credentials. `/api/health` remains liveness. This probe does not check every capability role, DNS, SMTP, worker backlog or DSN socket and must not be interpreted as a full delivery readiness guarantee. Startup privilege guards remain mandatory.
