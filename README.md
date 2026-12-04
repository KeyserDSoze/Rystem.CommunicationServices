# Rystem.CommunicationServices

Multi-tenant, self-hosted communication platform. First bounded context: outbound email.

## Current state

Initial domain authorization policy, four backend layer projects, minimal ASP.NET Core HTTP host and xUnit unit/integration test suites. No live mail transport, authentication endpoint, persistent store or production deployment yet.

```sh
dotnet restore Rystem.CommunicationServices.slnx
dotnet test Rystem.CommunicationServices.slnx -c Release
```

Run the host locally with `dotnet run --project src/backend/Applications --urls http://127.0.0.1:8081` and check `http://127.0.0.1:8081/api/health`. This is liveness only; readiness checks for dependencies will come with persistence. Requires .NET 11. See [development rules](AGENTS.md), [architecture](adr/0001-architecture.md), [security model](docs/security.md), [roadmap](docs/roadmap.md) and [GitHub epic #1](https://github.com/KeyserDSoze/Rystem.CommunicationServices/issues/1). Development on main; close work only after passing CI.
