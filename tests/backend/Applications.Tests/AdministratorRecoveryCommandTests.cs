using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Runs the built application with --reset-administrator against the database of a serving host.</summary>
public sealed class AdministratorRecoveryCommandTests : PostgresHostFixture
{
    private const string Temporary = "recovery-temporary-password-1";
    private const string Failed = "Administrator recovery failed; review private configuration.";
    private const string OneArgument = "Administrator recovery requires exactly one argument.";

    [Fact]
    public async Task Platform_administrator_is_recovered_unthrottled_without_sessions_and_audited()
    {
        using var session = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(session, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await Post(session, "password", new { oldPassword = Initial, newPassword = Replacement }, await Csrf(session))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(session, Replacement)).StatusCode);
        using var guesser = Client();
        for (var i = 0; i < 6; i++) await Login(guesser, "incorrect");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(guesser, Replacement)).StatusCode);
        var id = (Guid)(await ScalarAsync("SELECT id FROM administrators WHERE is_bootstrap"))!;
        await ExecuteAsync($"""
            INSERT INTO admin_attempt_windows(bucket,started_at,attempts) VALUES
                ('password:{id:N}',now(),5),('login-account:{id:N}',now(),20),('login-account:{Guid.NewGuid():N}',now(),20)
            ON CONFLICT (bucket) DO UPDATE SET attempts=excluded.attempts
            """);

        var run = await RunAsync("admin", null, Temporary);

        Assert.Equal((0, ""), (run.Exit, run.Error));
        var output = JsonDocument.Parse(run.Output).RootElement;
        Assert.True(output.GetProperty("recovered").GetBoolean());
        Assert.Equal(id, output.GetProperty("administratorId").GetGuid());
        Assert.DoesNotContain(Temporary, run.Output, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM admin_attempt_windows WHERE bucket LIKE '%{id:N}%'"));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM admin_attempt_windows WHERE bucket LIKE 'login-account:%'"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM admin_sessions"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM admin_devices"));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT count(*) FROM administrator_audit WHERE action='administrator.recovered'
                AND actor_administrator_id='{id}' AND target_administrator_id='{id}'
            """));
        Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync("/api/admin/auth/me")).StatusCode);
        using var operatorClient = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(operatorClient, Replacement)).StatusCode);
        using var recovered = await Login(operatorClient, Temporary);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.True((await recovered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mustChangePassword").GetBoolean());
    }

    [Fact]
    public async Task Recovery_removes_the_second_factor_so_it_can_be_enrolled_again()
    {
        var clock = new TestClock();
        await using var host = MfaHost(clock);
        using var browser = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Initial));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = Initial, newPassword = Replacement }));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Replacement));
        await Enrolment.CreateAsync(browser, clock);
        var id = (Guid)(await ScalarAsync("SELECT id FROM administrators WHERE is_bootstrap"))!;
        await ExecuteAsync($"""
            INSERT INTO admin_attempt_windows(bucket,started_at,attempts) VALUES ('code:{id:N}',now(),5)
            ON CONFLICT (bucket) DO UPDATE SET attempts=excluded.attempts
            """);

        var run = await RunAsync("admin", null, Temporary);

        Assert.Equal((0, ""), (run.Exit, run.Error));
        Assert.Equal(0L, await ScalarAsync("SELECT (SELECT count(*) FROM admin_mfa) + (SELECT count(*) FROM admin_recovery_codes)"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM admin_attempt_windows WHERE bucket LIKE '%{id:N}%'"));
        using var recovered = await browser.PostSignInAsync(Temporary);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.True((await recovered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaEnrollmentRequired").GetBoolean());
    }

    [Fact]
    public async Task A_disabled_tenant_administrator_is_enabled_and_recovered()
    {
        var (tenant, id) = await OrganizationAsync();

        var run = await RunAsync("owner", tenant, Temporary);

        Assert.Equal((0, ""), (run.Exit, run.Error));
        Assert.Equal(id, JsonDocument.Parse(run.Output).RootElement.GetProperty("administratorId").GetGuid());
        Assert.Equal(true, await ScalarAsync($"SELECT enabled AND must_change_password FROM administrators WHERE id='{id}'"));
        using var client = Client();
        Assert.Equal(HttpStatusCode.OK, (await Post(client, "login",
            new { username = "owner", password = Temporary, tenantId = tenant }, await Csrf(client))).StatusCode);
    }

    [Fact]
    public async Task A_suspended_organization_is_not_recovered()
    {
        var (tenant, id) = await OrganizationAsync();
        await ExecuteAsync($"UPDATE tenants SET active=false WHERE id='{tenant}'");
        var before = await StateAsync();

        var run = await RunAsync("owner", tenant, Temporary);

        Assert.Equal((1, "", Failed), (run.Exit, run.Output, run.Error.Trim()));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Wrong_arguments_settings_or_schema_change_nothing()
    {
        var (tenant, _) = await OrganizationAsync();
        var before = await StateAsync();

        var extra = await RunAsync("admin", null, Temporary, "--unexpected");
        Assert.Equal((1, "", OneArgument), (extra.Exit, extra.Output, extra.Error.Trim()));
        foreach (var (username, organization, password) in new (string?, object?, string?)[]
        {
            (null, null, Temporary), ("admin", null, null), ("admin", null, "too-short-password"),
            ("admin", null, new string('a', 129)), ("nobody", null, Temporary), ("owner", null, Temporary),
            ("admin", tenant, Temporary), ("owner", Guid.NewGuid(), Temporary), ("owner", "not-an-id", Temporary),
            ("owner", Guid.Empty, Temporary)
        })
        {
            var run = await RunAsync(username, organization, password);
            Assert.Equal((1, "", Failed), (run.Exit, run.Output, run.Error.Trim()));
        }
        Assert.Equal(before, await StateAsync());

        // The command never migrates: it needs the schema of its own build.
        await ExecuteAsync("DELETE FROM rystem_schema_migrations WHERE version=(SELECT max(version) FROM rystem_schema_migrations)");
        var outdated = await RunAsync("admin", null, Temporary);
        Assert.Equal((1, "", Failed), (outdated.Exit, outdated.Output, outdated.Error.Trim()));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task No_runtime_role_and_no_route_can_recover()
    {
        using var client = Client();
        Assert.DoesNotContain(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            // New single-use codes for one's own account are not account recovery.
            x => x.RoutePattern.RawText!.Contains("recover", StringComparison.OrdinalIgnoreCase) &&
                x.RoutePattern.RawText != "/api/admin/auth/mfa/recovery-codes");
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='{schema}' AND p.proname='rystem_recover_administrator'
                AND p.proacl IS NOT NULL AND NOT EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee<>p.proowner)
            """));
        var role = "recovery_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync($"CREATE ROLE {role} NOSUPERUSER; GRANT USAGE ON SCHEMA {schema} TO {role}");
        try
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteAsync($"SET ROLE {role}; SELECT rystem_recover_administrator(NULL,'admin','hash','')"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
        finally { await ExecuteAsync($"DROP OWNED BY {role}; DROP ROLE {role}"); }
    }

    [Fact]
    public async Task A_serving_host_refuses_configured_recovery_secrets()
    {
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Administration:Recovery:TemporaryPassword"] = Temporary
            })));
        Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
    }

    /// <summary>A second organization whose only administrator is disabled.</summary>
    private async Task<(Guid Tenant, Guid Id)> OrganizationAsync()
    {
        using var client = Client();
        var tenant = Guid.NewGuid();
        var id = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Recovery');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version,is_bootstrap,enabled)
            VALUES ('{tenant}','{id}','owner','unusable',false,0,false,false)
            """);
        return (tenant, id);
    }

    private Task<object?> StateAsync() => ScalarAsync("""
        SELECT (SELECT string_agg(id::text||password_hash||version::text||enabled::text||must_change_password::text,',' ORDER BY id)
            FROM administrators) || (SELECT count(*)::text FROM administrator_audit)
        """);

    private async Task<(int Exit, string Output, string Error)> RunAsync(string? username, object? tenant, string? password,
        string? extraArgument = null)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Applications.dll"));
        start.ArgumentList.Add("--reset-administrator");
        if (extraArgument is not null) start.ArgumentList.Add(extraArgument);
        // Remove inherited application configuration; inject only the synthetic fixture values.
        foreach (var name in start.Environment.Keys.ToArray())
            if (new[] { "ConnectionStrings__", "Administration__", "Email", "ASPNETCORE_", "DOTNET_ENVIRONMENT" }
                .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                start.Environment.Remove(name);
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ConnectionStrings__Postgres"] = ScopedConnection;
        if (username is not null) start.Environment["Administration__Recovery__Username"] = username;
        if (tenant is not null) start.Environment["Administration__Recovery__TenantId"] = tenant.ToString();
        if (password is not null) start.Environment["Administration__Recovery__TemporaryPassword"] = password;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Recovery process failed to start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(75));
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }
}
