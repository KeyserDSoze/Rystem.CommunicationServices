# ADR 0119 — Non-root application and collector container packaging

Status: accepted (#147, parent #5).

Build application and collector/admin targets from common .NET 11 SDK and ASP.NET runtime (framework reference required by infrastructure). Whitelist build context, no deployment credentials or captures. Runtime uses official non-root application UID, explicit entrypoints and no feature-enabling defaults. Separate isolated CI packaging job verifies same non-root UID, read-only/cap-drop/no-new-privileges health-only application bound on host loopback, disabled public route, network-disabled collector and ledger inventory on private mounts. Deployment instructions describe external TLS, restricted DB roles, private socket and secrets, Data Protection persistence and separate production relay. No production deployment, compose topology, pinned release digests or relay provisioning. Health check is liveness only.
