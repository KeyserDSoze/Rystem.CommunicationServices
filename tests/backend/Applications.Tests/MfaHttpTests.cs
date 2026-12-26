using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class MfaHttpTests : PostgresHostFixture
{
    private const string Wrong = "wrong-password-000000";
    private const string Profile = "/api/admin/profile";
    private const string Status = "/api/admin/auth/mfa";
    private const string Enrollment = "/api/admin/auth/mfa/enrollment";
    private const string Confirm = "/api/admin/auth/mfa/confirm";
    private const string Regenerate = "/api/admin/auth/mfa/recovery-codes";
    private readonly TestClock clock = new();
    private readonly LogCapture logs = new();

    [Fact]
    public async Task Without_a_second_factor_only_enrolment_password_change_and_sign_out_answer()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        var first = await SignedInAsync(browser, Initial);
        Assert.True(first.GetProperty("mustChangePassword").GetBoolean());
        Assert.True(first.GetProperty("mfaEnrollmentRequired").GetBoolean());
        // Enrolment waits for the initial password to be replaced.
        await RefusedAsync(await browser.SendAsync(HttpMethod.Post, Enrollment, new { }), HttpStatusCode.Forbidden, "forbidden");
        await RefusedAsync(await browser.SendAsync(HttpMethod.Get, Status), HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = Initial, newPassword = Replacement }));
        var state = await SignedInAsync(browser, Replacement);
        Assert.True(state.GetProperty("mfaEnrollmentRequired").GetBoolean());
        Assert.False(state.GetProperty("mustChangePassword").GetBoolean());

        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(x => x.RoutePattern.RawText!.StartsWith("/api/admin/", StringComparison.Ordinal))
            .SelectMany(x => x.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(method =>
                (Method: new HttpMethod(method), Path: System.Text.RegularExpressions.Regex.Replace(
                    x.RoutePattern.RawText!, @"\{\w+:guid\}", Guid.NewGuid().ToString()).TrimEnd('/'))))
            .ToArray();
        string[] open = ["/api/admin/auth/csrf", "/api/admin/auth/me", "/api/admin/auth/login", "/api/admin/auth/password",
            "/api/admin/auth/logout", "/api/admin/auth/entra", Status, Enrollment, Confirm];
        var restricted = routes.Where(x => !open.Contains(x.Path)).ToArray();
        Assert.True(restricted.Length >= 30);
        Assert.Contains(restricted, x => x.Path == Regenerate);
        foreach (var route in restricted)
            await RefusedAsync(await browser.SendAsync(route.Method, route.Path, route.Method == HttpMethod.Get ? null : new { }),
                HttpStatusCode.Forbidden, "forbidden");
        // A password alone never makes a browser known.
        Assert.Null(browser.Cookie(TestBrowser.Device));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM admin_devices"));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/logout", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, "/api/admin/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Enrolment_shows_secret_and_codes_once_ends_sessions_and_then_requires_a_code()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        await PasswordReplacedAsync(browser);
        using var other = new TestBrowser(host, "198.51.100.11");
        await SignedInAsync(other, Replacement);

        using var started = await browser.SendAsync(HttpMethod.Post, Enrollment, new { });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.True(started.Headers.CacheControl?.NoStore);
        var enrolment = await started.Content.ReadFromJsonAsync<JsonElement>();
        var key = enrolment.GetProperty("secret").GetString()!;
        Assert.Matches("^[A-Z2-7]{32}$", key);
        Assert.StartsWith("otpauth://totp/Rystem:admin", enrolment.GetProperty("uri").GetString());
        Assert.Contains("secret=" + key, enrolment.GetProperty("uri").GetString());
        var secret = Enrolment.Decode(key);
        // Encrypted at rest: the column does not hold the key.
        Assert.False((bool)(await ScalarAsync($"SELECT position(decode('{Convert.ToHexString(secret)}','hex') in pending_secret) > 0 FROM admin_mfa"))!);
        Assert.False(await FlagAsync(browser, "mfaVerified"));
        Assert.False((await ReadAsync(browser, Status)).GetProperty("enrolled").GetBoolean());

        await RefusedAsync(await browser.SendAsync(HttpMethod.Post, Confirm, new { code = "000000" == clock.Code(secret) ? "000001" : "000000" }),
            HttpStatusCode.BadRequest, "mfa_invalid");
        using var confirmed = await browser.SendAsync(HttpMethod.Post, Confirm, new { code = clock.Code(secret) });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var codes = (await confirmed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes")
            .EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(10, codes.Length);
        foreach (var session in new[] { browser, other })
            Assert.Equal(HttpStatusCode.Unauthorized, (await session.SendAsync(HttpMethod.Get, Profile)).StatusCode);

        await RefusedAsync(await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login",
            new { username = "admin", password = Replacement }), HttpStatusCode.Unauthorized, "mfa_required");
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM admin_sessions"));
        // The confirmation already used the code of this step.
        Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await browser.SignInWithCodeAsync(Replacement, clock.Code(secret)));
        clock.NextStep();
        var used = clock.Code(secret);
        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, used));
        Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await browser.SignInWithCodeAsync(Replacement, used));
        Assert.NotNull(browser.Cookie(TestBrowser.Device));
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, Profile)).StatusCode);
        Assert.True(await FlagAsync(browser, "mfaVerified"));
        Assert.False(await FlagAsync(browser, "mfaEnrollmentRequired"));

        using var status = await browser.SendAsync(HttpMethod.Get, Status);
        var text = await status.Content.ReadAsStringAsync();
        Assert.Equal("{\"enrolled\":true,\"recoveryCodesRemaining\":10}", text);
        // Neither the key nor a recovery code is stored, returned again, audited or logged.
        var stored = (string)(await ScalarAsync("""
            SELECT coalesce((SELECT string_agg(row_to_json(m)::text,'') FROM admin_mfa m),'')
                || coalesce((SELECT string_agg(row_to_json(c)::text,'') FROM admin_recovery_codes c),'')
                || coalesce((SELECT string_agg(row_to_json(a)::text,'') FROM administrator_audit a),'')
            """))!;
        using var audit = await browser.SendAsync(HttpMethod.Get, "/api/admin/organizations/current/audit?limit=50");
        var feed = await audit.Content.ReadAsStringAsync();
        Assert.Contains("administrator.mfa_enrolled", feed);
        foreach (var value in codes.Append(codes[0].Replace("-", "")).Append(key).Append(Convert.ToHexString(secret)))
        {
            Assert.DoesNotContain(value, stored, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, feed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(logs.Messages, x => x.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task A_recovery_code_signs_in_once()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        var enrolment = await EnrolledAsync(browser);
        var typed = enrolment.RecoveryCodes[0].Replace("-", "").ToLowerInvariant();

        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, typed));
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, Profile)).StatusCode);
        Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await browser.SignInWithCodeAsync(Replacement, typed));
        Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"),
            await browser.SignInWithCodeAsync(Replacement, enrolment.RecoveryCodes[0]));
        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, enrolment.RecoveryCodes[1]));
        Assert.Equal(8, (await ReadAsync(browser, Status)).GetProperty("recoveryCodesRemaining").GetInt32());
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM administrator_audit WHERE action='administrator.recovery_code_used'"));
    }

    [Fact]
    public async Task Two_simultaneous_submissions_of_one_code_create_one_session()
    {
        await using var host = Host();
        using var setup = new TestBrowser(host, "198.51.100.10");
        var enrolment = await EnrolledAsync(setup);
        foreach (var code in new[] { clock.Code(enrolment.Secret), enrolment.RecoveryCodes[0] })
        {
            await ExecuteAsync("DELETE FROM admin_attempt_windows");
            var browsers = Enumerable.Range(1, 5).Select(i => new TestBrowser(host, "203.0.113." + i)).ToArray();
            var results = await Task.WhenAll(browsers.Select(x => x.SignInWithCodeAsync(Replacement, code)));
            Assert.Single(results, x => x.Status == HttpStatusCode.OK);
            Assert.All(results.Where(x => x.Status != HttpStatusCode.OK), x =>
                Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), x));
            foreach (var browser in browsers) browser.Dispose();
        }
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM admin_sessions"));
    }

    [Fact]
    public async Task Code_guesses_are_limited_per_account_without_blocking_a_known_browser()
    {
        await using var host = Host();
        using var known = new TestBrowser(host, "198.51.100.10");
        var enrolment = await EnrolledAsync(known);
        Assert.Equal((HttpStatusCode.OK, null), await known.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));
        await ExecuteAsync("DELETE FROM admin_attempt_windows");

        // Guessing from many addresses with the right password: five codes a minute for the whole account.
        var bad = new string(clock.Code(enrolment.Secret) == "000000" ? '1' : '0', 6);
        for (var i = 0; i < 5; i++)
        {
            using var guesser = new TestBrowser(host, "203.0.113." + i);
            Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await guesser.SignInWithCodeAsync(Replacement, bad));
        }
        clock.NextStep();
        using var sixth = new TestBrowser(host, "203.0.113.60");
        Assert.Equal((HttpStatusCode.TooManyRequests, "throttled"),
            await sixth.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));
        Assert.Equal((HttpStatusCode.OK, null), await known.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));

        // Ten wrong codes in a row stop unknown browsers beyond the minute windows.
        for (var i = 0; i < 10; i++)
        {
            await ExecuteAsync("DELETE FROM admin_attempt_windows");
            using var guesser = new TestBrowser(host, "203.0.113." + (100 + i));
            Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await guesser.SignInWithCodeAsync(Replacement, bad));
        }
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        clock.NextStep();
        using var later = new TestBrowser(host, "203.0.113.61");
        Assert.Equal((HttpStatusCode.TooManyRequests, "throttled"),
            await later.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));
        Assert.Equal((HttpStatusCode.OK, null), await known.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));
        // A correct code clears the run of failures.
        clock.NextStep();
        Assert.Equal((HttpStatusCode.OK, null), await later.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));
    }

    [Fact]
    public async Task Nothing_about_the_second_factor_is_told_before_the_password_is_right()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        await PasswordReplacedAsync(browser);
        var answers = new List<string>();
        for (var enrolled = 0; enrolled < 2; enrolled++)
        {
            await ExecuteAsync("DELETE FROM admin_attempt_windows");
            foreach (var code in new string?[] { null, "123456", "AAAA-AAAA-AAAA-AAAA" })
            {
                using var stranger = new TestBrowser(host, "203.0.113." + enrolled);
                using var response = await stranger.SendAsync(HttpMethod.Post, "/api/admin/auth/login",
                    new { username = "admin", password = Wrong, code });
                answers.Add((int)response.StatusCode + " " + await response.Content.ReadAsStringAsync());
            }
            if (enrolled == 0)
            {
                await ExecuteAsync("DELETE FROM admin_attempt_windows");
                await SignedInAsync(browser, Replacement);
                await Enrolment.CreateAsync(browser, clock);
            }
        }
        Assert.Equal("401 {\"code\":\"invalid_credentials\"}", Assert.Single(answers.Distinct()));
    }

    [Fact]
    public async Task A_factor_that_cannot_be_read_signs_nobody_in()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        var enrolment = await EnrolledAsync(browser);
        // A second account's ciphertext is bound to that account and cannot be moved here.
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, clock.Code(enrolment.Secret)));
        const string temporary = "member-temporary-password-1";
        using var created = await browser.SendAsync(HttpMethod.Post, "/api/admin/organizations/current/administrators",
            new { username = "second", initialPassword = temporary });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var tenant = (Guid)(await ScalarAsync("SELECT tenant_id FROM administrators WHERE is_bootstrap"))!;
        using var member = new TestBrowser(host, "198.51.100.20");
        Assert.Equal(HttpStatusCode.OK, await member.SignInAsync(temporary, "second", tenant));
        Assert.Equal(HttpStatusCode.NoContent, await member.PostAsync("/api/admin/auth/password",
            new { oldPassword = temporary, newPassword = Replacement }));
        Assert.Equal(HttpStatusCode.OK, await member.SignInAsync(Replacement, "second", tenant));
        var second = await Enrolment.CreateAsync(member, clock);
        await ExecuteAsync("""
            UPDATE admin_mfa SET secret = (SELECT secret FROM admin_mfa m JOIN administrators a
                ON a.id = m.administrator_id WHERE a.username = 'second')
            WHERE administrator_id = (SELECT id FROM administrators WHERE is_bootstrap)
            """);

        clock.NextStep();
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        using var fresh = new TestBrowser(host, "203.0.113.5");
        foreach (var code in new[] { clock.Code(second.Secret), clock.Code(enrolment.Secret), enrolment.RecoveryCodes[0] })
            Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await fresh.SignInWithCodeAsync(Replacement, code));
        await RefusedAsync(await fresh.SendAsync(HttpMethod.Post, "/api/admin/auth/login",
            new { username = "admin", password = Replacement }), HttpStatusCode.Unauthorized, "mfa_required");
        Assert.Contains(logs.Messages, x => x.Contains("second factor could not be read", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Replacing_the_factor_and_new_recovery_codes_need_password_and_code()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        var old = await EnrolledAsync(browser);
        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, clock.Code(old.Secret)));
        clock.NextStep();

        foreach (var path in new[] { Enrollment, Regenerate })
        {
            await RefusedAsync(await browser.SendAsync(HttpMethod.Post, path, new { }), HttpStatusCode.BadRequest, "password_rejected");
            await RefusedAsync(await browser.SendAsync(HttpMethod.Post, path, new { password = Wrong, code = clock.Code(old.Secret) }),
                HttpStatusCode.BadRequest, "password_rejected");
            await RefusedAsync(await browser.SendAsync(HttpMethod.Post, path, new { password = Replacement }),
                HttpStatusCode.BadRequest, "mfa_invalid");
        }
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        using var regenerated = await browser.SendAsync(HttpMethod.Post, Regenerate,
            new { password = Replacement, code = clock.Code(old.Secret) });
        Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode);
        var codes = (await regenerated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes")
            .EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(10, codes.Length);
        Assert.Empty(codes.Intersect(old.RecoveryCodes));
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Get, Profile)).StatusCode);
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await browser.SignInWithCodeAsync(Replacement, old.RecoveryCodes[0]));

        // The old authenticator keeps working until the new one is confirmed.
        using var started = await browser.SendAsync(HttpMethod.Post, Enrollment, new { password = Replacement, code = codes[0] });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var fresh = Enrolment.Decode((await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!);
        Assert.NotEqual(old.Secret, fresh);
        clock.NextStep();
        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, clock.Code(old.Secret)));
        using var confirmed = await browser.SendAsync(HttpMethod.Post, Confirm, new { code = clock.Code(fresh) });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Get, Profile)).StatusCode);
        clock.NextStep();
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        foreach (var gone in new[] { clock.Code(old.Secret), codes[1] })
            Assert.Equal((HttpStatusCode.Unauthorized, "mfa_invalid"), await browser.SignInWithCodeAsync(Replacement, gone));
        Assert.Equal((HttpStatusCode.OK, null), await browser.SignInWithCodeAsync(Replacement, clock.Code(fresh)));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM administrator_audit WHERE action='administrator.mfa_replaced'"));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM administrator_audit WHERE action='administrator.recovery_codes_regenerated'"));
    }

    [Fact]
    public async Task A_replaced_or_expired_enrolment_cannot_be_confirmed_and_enrolment_forgets_known_browsers()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        await PasswordReplacedAsync(browser);
        await SignedInAsync(browser, Replacement);
        await RefusedAsync(await browser.SendAsync(HttpMethod.Post, Confirm, new { code = "123456" }),
            HttpStatusCode.BadRequest, "mfa_invalid");
        async Task<byte[]> Start()
        {
            using var response = await browser.SendAsync(HttpMethod.Post, Enrollment, new { });
            return Enrolment.Decode((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!);
        }
        var abandoned = await Start();
        var current = await Start();
        await RefusedAsync(await browser.SendAsync(HttpMethod.Post, Confirm, new { code = clock.Code(abandoned) }),
            HttpStatusCode.BadRequest, "mfa_invalid");
        await ExecuteAsync("UPDATE admin_mfa SET pending_expires_at = clock_timestamp() - interval '1 second'");
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        await RefusedAsync(await browser.SendAsync(HttpMethod.Post, Confirm, new { code = clock.Code(current) }),
            HttpStatusCode.BadRequest, "mfa_invalid");
        // A browser known from before the factor existed proved only a password.
        await ExecuteAsync("""
            INSERT INTO admin_devices(token_digest, tenant_id, administrator_id, expires_at)
            SELECT sha256('before'::bytea), tenant_id, id, now() + interval '1 day' FROM administrators WHERE is_bootstrap
            """);
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        await Enrolment.CreateAsync(browser, clock);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM admin_devices"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task The_requirement_cannot_be_switched_off_outside_development_and_testing(string environment)
    {
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder => builder.UseEnvironment(environment));
        var failure = Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("Administration:RequireMfa", failure.Message);
    }

    private WebApplicationFactory<Program> Host() => MfaHost(clock).WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailDkim:Enabled"] = "true",
            ["EmailDkim:WrappingKeyId"] = "mfa-test-kek",
            ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray())
        }));
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
    });

    private static async Task<JsonElement> SignedInAsync(TestBrowser browser, string password)
    {
        using var response = await browser.PostSignInAsync(password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task PasswordReplacedAsync(TestBrowser browser)
    {
        await SignedInAsync(browser, Initial);
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = Initial, newPassword = Replacement }));
        await SignedInAsync(browser, Replacement);
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
    }

    private async Task<Enrolment> EnrolledAsync(TestBrowser browser)
    {
        await PasswordReplacedAsync(browser);
        await SignedInAsync(browser, Replacement);
        var enrolment = await Enrolment.CreateAsync(browser, clock);
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        return enrolment;
    }

    private static async Task<JsonElement> ReadAsync(TestBrowser browser, string path)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<bool> FlagAsync(TestBrowser browser, string name) =>
        (await ReadAsync(browser, "/api/admin/auth/me")).GetProperty(name).GetBoolean();

    private static async Task RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal($"{{\"code\":\"{code}\"}}", await response.Content.ReadAsStringAsync());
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

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception) + " " + exception?.Message);
        public void Dispose() { }
    }
}
