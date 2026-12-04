# Administration persistence

The initial administrator persistence use case is implemented in Business/Administration, using a PostgreSQL adapter in Infrastructures/Administration. This is not yet a login API. Issue #11 tracks this increment; #12 tracks HTTP and session security.

Current behavior: explicit bootstrap creates one default tenant and its administrator, hashes the supplied password, requires a password change and never resets an existing account. The application service may replace a password with the old password and correct tenant/admin IDs. Its versioned update rejects stale writes.

## Run tests locally

Start a dedicated disposable test database (never point these tests at production):

```sh
docker run --rm -d --name rystem-test-db -p 127.0.0.1:5432:5432 -e POSTGRES_DB=rystem_test -e POSTGRES_USER=rystem -e POSTGRES_PASSWORD=rystem_test postgres:17
docker exec rystem-test-db pg_isready -U rystem -d rystem_test
dotnet test Rystem.CommunicationServices.slnx -c Release
docker stop rystem-test-db
```

Wait until pg_isready reports acceptance before testing. TEST_POSTGRES overrides the default localhost test connection. Tests create/drop an isolated random schema and require schema creation privileges. GitHub Actions provides PostgreSQL automatically. The application host remains liveness-only; migration and bootstrap are not yet invoked at startup.
