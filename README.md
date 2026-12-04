# Rystem.CommunicationServices

Multi-tenant, self-hosted communication platform. First bounded context: outbound email.

## Current state

Initial domain authorization policy and xUnit test suite. No live mail transport, authentication endpoint, persistent store or production deployment yet.

```sh
dotnet restore Rystem.CommunicationServices.slnx
dotnet test Rystem.CommunicationServices.slnx -c Release
```

Requires .NET 11. See [development rules](AGENTS.md), [architecture](adr/0001-architecture.md), [security model](docs/security.md), [roadmap](docs/roadmap.md) and [GitHub epic #1](https://github.com/KeyserDSoze/Rystem.CommunicationServices/issues/1). Development on main; close work only after passing CI.
