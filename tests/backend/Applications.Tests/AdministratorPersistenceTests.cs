using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class AdministratorPersistenceTests : IAsyncLifetime
{
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string connectionString = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private NpgsqlDataSource source = null!;
    private PostgresAdministratorStore store = null!;
    private readonly IdentityPasswordHasher hasher = new();
    private AdministratorService Service => new(store, hasher);

    public async Task InitializeAsync()
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
        await command.ExecuteNonQueryAsync();
        source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString);
        store = new(source);
    }

    public async Task DisposeAsync()
    {
        if (source is not null) await source.DisposeAsync();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Development_bootstrap_is_idempotent_and_forces_password_change()
    {
        await store.MigrateAsync();
        await store.MigrateAsync();
        await Service.BootstrapAsync(null, true);
        var first = Assert.IsType<Rystem.CommunicationServices.Domains.Administration.Administrator>(await store.FindBootstrapAsync());
        Assert.Equal("admin", first.Username);
        Assert.True(first.MustChangePassword);
        Assert.NotEqual("admin", first.PasswordHash);
        Assert.True(hasher.Verify(first.PasswordHash, "admin"));
        await Service.BootstrapAsync("another-initial-password", false);
        var second = await store.FindBootstrapAsync();
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task Production_requires_nondefault_secret_and_can_restart_without_it()
    {
        await store.MigrateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Service.BootstrapAsync(null, false));
        await Assert.ThrowsAsync<ArgumentException>(() => Service.BootstrapAsync("admin", false));
        Assert.Null(await store.FindBootstrapAsync());
        await Service.BootstrapAsync("unique-production-secret-123", false);
        await Service.BootstrapAsync(null, false);
        Assert.True(hasher.Verify((await store.FindBootstrapAsync())!.PasswordHash, "unique-production-secret-123"));
    }

    [Fact]
    public async Task Password_change_is_tenant_scoped_and_invalidates_old_password()
    {
        await store.MigrateAsync();
        await Service.BootstrapAsync(null, true);
        var admin = (await store.FindBootstrapAsync())!;
        Assert.Null(await store.FindAsync(Guid.NewGuid(), admin.Id));
        Assert.False(await Service.ChangePasswordAsync(Guid.NewGuid(), admin.Id, "admin", "new-password-with-length"));
        Assert.False(await Service.ChangePasswordAsync(admin.TenantId, admin.Id, "wrong", "new-password-with-length"));
        Assert.False(await Service.ChangePasswordAsync(admin.TenantId, admin.Id, "admin", "short"));
        Assert.True(await Service.ChangePasswordAsync(admin.TenantId, admin.Id, "admin", "new-password-with-length"));
        var changed = (await store.FindAsync(admin.TenantId, admin.Id))!;
        Assert.False(changed.MustChangePassword);
        Assert.Equal(admin.Version + 1, changed.Version);
        Assert.False(hasher.Verify(changed.PasswordHash, "admin"));
        Assert.True(hasher.Verify(changed.PasswordHash, "new-password-with-length"));
        Assert.False(await store.TryReplacePasswordAsync(admin.TenantId, admin.Id, admin.Version, hasher.Hash("stale-password-value")));
        Assert.False(await Service.ChangePasswordAsync(admin.TenantId, admin.Id, "new-password-with-length", "new-password-with-length"));
    }

    [Fact]
    public async Task Concurrent_bootstrap_creates_only_one_tenant_and_admin()
    {
        await Task.WhenAll(store.MigrateAsync(), store.MigrateAsync());
        await Task.WhenAll(Service.BootstrapAsync(null, true), Service.BootstrapAsync(null, true));
        Assert.NotNull(await store.FindBootstrapAsync());
        await using var command = source.CreateCommand("SELECT (SELECT count(*) FROM tenants), (SELECT count(*) FROM administrators)");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
    }

    [Fact]
    public void Password_hashes_are_salted_and_malformed_hashes_fail_closed()
    {
        var first = hasher.Hash("same-password-with-length");
        var second = hasher.Hash("same-password-with-length");
        Assert.NotEqual(first, second);
        Assert.True(hasher.Verify(first, "same-password-with-length"));
        Assert.False(hasher.Verify(first, "incorrect"));
        Assert.False(hasher.Verify("not-base64", "incorrect"));
    }
}
