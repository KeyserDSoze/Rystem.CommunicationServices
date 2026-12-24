using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class AdministratorResetHttpTests : PostgresHostFixture
{
    private const string Temporary = "reset-temporary-password-1";
    private const string MemberInitial = "member-temporary-password-1";
    private const string MemberPassword = "member-replaced-password-1";
    private const string Organizations = "/api/admin/organizations";
    private const string Administrators = Organizations + "/current/administrators";

    private sealed record Account(Guid TenantId, Guid Id, string Username, HttpClient Client) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    [Fact]
    public async Task Reset_replaces_the_password_and_ends_sessions_and_known_browsers()
    {
        using var admin = await PlatformAsync();
        using var colleague = await ColleagueAsync(admin, "second");
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM admin_devices WHERE administrator_id='{colleague.Id}'"));

        using (var reset = await ResetAsync(admin.Client, colleague.Id, Temporary))
        {
            Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
            Assert.Empty(await reset.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await colleague.Client.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM admin_devices WHERE administrator_id='{colleague.Id}'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM admin_sessions WHERE administrator_id='{colleague.Id}'"));
        using var former = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn(former, admin.TenantId, "second", MemberPassword)).StatusCode);
        using var signedIn = await SignIn(former, admin.TenantId, "second", Temporary);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.True((await signedIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await former.GetAsync("/api/admin/profile")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync("/api/admin/profile")).StatusCode);

        var audit = await admin.Client.GetFromJsonAsync<JsonElement>(Organizations + "/current/audit?limit=50");
        var entry = Assert.Single(audit.EnumerateArray(), x => x.GetProperty("action").GetString() == "administrator.password_reset");
        Assert.Equal(admin.Id, entry.GetProperty("actorAdministratorId").GetGuid());
        Assert.Equal(colleague.Id, entry.GetProperty("targetAdministratorId").GetGuid());
        Assert.DoesNotContain(Temporary, audit.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_platform_foreign_and_invalid_resets_are_refused_and_change_nothing()
    {
        using var admin = await PlatformAsync();
        using var colleague = await ColleagueAsync(admin, "second");
        using var foreign = await OrganizationAsync(admin);
        using var foreignColleague = await ColleagueAsync(foreign, "other");
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        var before = await HashesAsync();

        await Refused(await ResetAsync(admin.Client, admin.Id, Temporary), HttpStatusCode.Forbidden, "forbidden");
        await Refused(await ResetAsync(colleague.Client, colleague.Id, Temporary), HttpStatusCode.Forbidden, "forbidden");
        await Refused(await ResetAsync(colleague.Client, admin.Id, Temporary), HttpStatusCode.Forbidden, "forbidden");
        // Another organization's accounts do not exist for the caller, in either direction.
        await Refused(await ResetAsync(admin.Client, foreign.Id, Temporary), HttpStatusCode.NotFound, "not_found");
        await Refused(await ResetAsync(admin.Client, foreignColleague.Id, Temporary), HttpStatusCode.NotFound, "not_found");
        await Refused(await ResetAsync(foreign.Client, admin.Id, Temporary), HttpStatusCode.NotFound, "not_found");
        await Refused(await ResetAsync(foreign.Client, colleague.Id, Temporary), HttpStatusCode.NotFound, "not_found");
        await Refused(await ResetAsync(admin.Client, Guid.NewGuid(), Temporary), HttpStatusCode.NotFound, "not_found");
        foreach (var weak in new[] { null, "short", new string('a', 19), new string(' ', 20), new string('a', 129) })
            await Refused(await ResetAsync(admin.Client, colleague.Id, weak), HttpStatusCode.BadRequest, "password_rejected");
        await Refused(await admin.Client.PostAsJsonAsync($"{Administrators}/{colleague.Id}/reset",
            new { temporaryPassword = Temporary }), HttpStatusCode.BadRequest, "csrf_invalid");
        using var anonymous = Client();
        await Refused(await ResetAsync(anonymous, colleague.Id, Temporary), HttpStatusCode.Unauthorized, "unauthorized");

        Assert.Equal(before, await HashesAsync());
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM administrator_audit WHERE action='administrator.password_reset'"));
    }

    [Fact]
    public async Task An_administrator_who_has_not_replaced_the_initial_password_cannot_reset()
    {
        using var admin = await PlatformAsync();
        var target = await CreateAsync(admin.Client, "target");
        await CreateAsync(admin.Client, "fresh");
        using var client = Client();
        Assert.Equal(HttpStatusCode.OK, (await SignIn(client, admin.TenantId, "fresh", MemberInitial)).StatusCode);
        await Refused(await ResetAsync(client, target, Temporary), HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task A_stale_or_disabled_actor_cannot_reset()
    {
        using var admin = await PlatformAsync();
        using var colleague = await ColleagueAsync(admin, "second");
        var service = factory.Services.GetRequiredService<MembershipService>();
        var version = (long)(await ScalarAsync($"SELECT version FROM administrators WHERE id='{colleague.Id}'"))!;
        var before = await HashesAsync();

        Assert.Equal(MembershipStatus.Forbidden, await service.ResetPasswordAsync(
            new MembershipActor(admin.TenantId, colleague.Id, version - 1), admin.Id, Temporary, null, default));
        var target = await CreateAsync(admin.Client, "target");
        Assert.Equal(MembershipStatus.Forbidden, await service.ResetPasswordAsync(
            new MembershipActor(admin.TenantId, colleague.Id, version - 1), target, Temporary, null, default));
        await ExecuteAsync($"UPDATE administrators SET enabled=false WHERE id='{colleague.Id}'");
        Assert.Equal(MembershipStatus.Forbidden, await service.ResetPasswordAsync(
            new MembershipActor(admin.TenantId, colleague.Id, version), target, Temporary, null, default));

        Assert.Equal(before, (await HashesAsync()).Where(x => !x.StartsWith(target.ToString(), StringComparison.Ordinal)));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM administrator_audit WHERE action='administrator.password_reset'"));
    }

    [Fact]
    public async Task A_disabled_account_is_reset_without_being_enabled()
    {
        using var admin = await PlatformAsync();
        var target = await CreateAsync(admin.Client, "second");
        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin.Client, $"{Administrators}/{target}/enabled", new { enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ResetAsync(admin.Client, target, Temporary)).StatusCode);
        using var client = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn(client, admin.TenantId, "second", Temporary)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(admin.Client, $"{Administrators}/{target}/enabled", new { enabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(client, admin.TenantId, "second", Temporary)).StatusCode);
    }

    [Fact]
    public async Task Reset_needs_the_actors_code_and_removes_the_targets_second_factor()
    {
        var clock = new TestClock();
        await using var host = MfaHost(clock);
        using var admin = new TestBrowser(host, "198.51.100.10");
        var own = await EnrolledAsync(admin, clock, "admin", Initial, Replacement, null);
        var tenant = (Guid)(await ScalarAsync("SELECT tenant_id FROM administrators WHERE is_bootstrap"))!;
        using var created = await admin.SendAsync(HttpMethod.Post, Administrators, new { username = "second", initialPassword = MemberInitial });
        var target = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var colleague = new TestBrowser(host, "198.51.100.20");
        var theirs = await EnrolledAsync(colleague, clock, "second", MemberInitial, MemberPassword, tenant);
        var before = await HashesAsync();
        var reset = $"{Administrators}/{target}/reset";

        foreach (var code in new string?[] { null, "", "123", theirs.RecoveryCodes[1], own.RecoveryCodes[0].Replace('-', '.') })
        {
            await ExecuteAsync("DELETE FROM admin_attempt_windows");
            await Refused(await admin.SendAsync(HttpMethod.Post, reset, new { temporaryPassword = Temporary, code }),
                HttpStatusCode.BadRequest, "mfa_invalid");
        }
        Assert.Equal(before, await HashesAsync());
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM admin_mfa WHERE administrator_id='{target}' AND secret IS NOT NULL"));

        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        clock.NextStep();
        using (var done = await admin.SendAsync(HttpMethod.Post, reset, new { temporaryPassword = Temporary, code = clock.Code(own.Secret) }))
            Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        foreach (var table in new[] { "admin_mfa", "admin_recovery_codes", "admin_devices", "admin_sessions" })
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {table} WHERE administrator_id='{target}'"));
        using var again = await colleague.PostSignInAsync(Temporary, "second", tenant);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var state = await again.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(state.GetProperty("mustChangePassword").GetBoolean());
        Assert.True(state.GetProperty("mfaEnrollmentRequired").GetBoolean());
        // The actor keeps its own factor.
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM admin_mfa WHERE secret IS NOT NULL"));
    }

    /// <summary>Replaces the temporary password, enrols and signs in with a code.</summary>
    private async Task<Enrolment> EnrolledAsync(TestBrowser browser, TestClock clock, string username, string initial,
        string password, Guid? tenantId)
    {
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(initial, username, tenantId));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = initial, newPassword = password }));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(password, username, tenantId));
        var enrolment = await Enrolment.CreateAsync(browser, clock);
        Assert.Equal(HttpStatusCode.OK, (await browser.SignInWithCodeAsync(password, clock.Code(enrolment.Secret), username, tenantId)).Status);
        clock.NextStep();
        return enrolment;
    }

    private async Task<Account> PlatformAsync()
    {
        var client = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(client, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await Post(client, "password", new { oldPassword = Initial, newPassword = Replacement }, await Csrf(client))).StatusCode);
        using var response = await Login(client, Replacement);
        var state = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new(state.GetProperty("tenantId").GetGuid(), state.GetProperty("id").GetGuid(), "admin", client);
    }

    /// <summary>A second administrator who has replaced the temporary password and is signed in.</summary>
    private async Task<Account> ColleagueAsync(Account creator, string username)
    {
        await CreateAsync(creator.Client, username);
        return await FirstAccessAsync(creator.TenantId, username);
    }

    private async Task<Account> OrganizationAsync(Account platform)
    {
        using var created = await Send(platform.Client, Organizations,
            new { name = "Other", username = "owner", initialPassword = MemberInitial });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var tenant = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        return await FirstAccessAsync(tenant, "owner");
    }

    private async Task<Account> FirstAccessAsync(Guid tenantId, string username)
    {
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        var client = Client();
        Assert.Equal(HttpStatusCode.OK, (await SignIn(client, tenantId, username, MemberInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await Post(client, "password", new { oldPassword = MemberInitial, newPassword = MemberPassword }, await Csrf(client))).StatusCode);
        using var response = await SignIn(client, tenantId, username, MemberPassword);
        var state = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new(tenantId, state.GetProperty("id").GetGuid(), username, client);
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string username)
    {
        using var response = await Send(client, Administrators, new { username, initialPassword = MemberInitial });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<HttpResponseMessage> SignIn(HttpClient client, Guid tenantId, string username, string password) =>
        await Post(client, "login", new { username, password, tenantId }, await Csrf(client));

    private static Task<HttpResponseMessage> ResetAsync(HttpClient client, Guid target, string? temporaryPassword) =>
        Send(client, $"{Administrators}/{target}/reset", new { temporaryPassword });

    private static async Task<HttpResponseMessage> Send(HttpClient client, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-CSRF-TOKEN", await Csrf(client));
        return await client.SendAsync(request);
    }

    private static async Task Refused(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal($"{{\"code\":\"{code}\"}}", await response.Content.ReadAsStringAsync());
        }
    }

    private async Task<string[]> HashesAsync()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id::text || ' ' || password_hash || ' ' || version FROM administrators ORDER BY id", db);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return [.. rows];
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
