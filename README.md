# Rystem.CommunicationServices

Multi-tenant, self-hosted communication platform. First bounded context: outbound email.

## Current state

Initial domain authorization policy, four backend layer projects, minimal ASP.NET Core HTTP host and xUnit unit/integration test suites. PostgreSQL administration persistence and bootstrap use cases are implemented and covered by real-database tests. No live mail transport, public authentication endpoint, startup database wiring or production deployment yet.

```sh
docker run --rm -d --name rystem-test-db -p 127.0.0.1:5432:5432 -e POSTGRES_DB=rystem_test -e POSTGRES_USER=rystem -e POSTGRES_PASSWORD=rystem_test postgres:17
# Wait until docker exec rystem-test-db pg_isready -U rystem -d rystem_test reports ready.
dotnet restore Rystem.CommunicationServices.slnx
dotnet test Rystem.CommunicationServices.slnx -c Release
docker stop rystem-test-db
```

Run the host locally with `dotnet run --project src/backend/Applications --urls http://127.0.0.1:8081` and check `http://127.0.0.1:8081/api/health`. This is liveness only; readiness checks for dependencies will come with persistence. Requires .NET 11. See [administration persistence](docs/administration.md) for TEST_POSTGRES and test setup. See [development rules](AGENTS.md), [architecture](adr/0001-architecture.md), [security model](docs/security.md), [roadmap](docs/roadmap.md) and [GitHub epic #1](https://github.com/KeyserDSoze/Rystem.CommunicationServices/issues/1). Development on main; close work only after passing CI.
