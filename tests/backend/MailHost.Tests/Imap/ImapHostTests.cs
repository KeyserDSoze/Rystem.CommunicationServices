using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.MailHost.Hosting;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>The imap role as a process (009-FR-009, FR-029, FR-030; 007 host contract).</summary>
[Collection("DKIM signing")]
public sealed class ImapHostTests : ImapHostFixture
{
    [Fact]
    public async Task The_role_is_disabled_by_default_alive_and_listens_for_nothing()
    {
        await using var host = Host(new() { ["MailHost:Role"] = "imap" });
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Null(host.Services.GetService<TcpListenerService>());
    }

    [Fact]
    public async Task An_enabled_role_speaks_IMAP_only_inside_TLS_and_reports_ready()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        await using var wire = await world.WireAsync(host);
        Assert.Equal("* OK [CAPABILITY IMAP4rev1 LITERAL- SASL-IR AUTH=PLAIN AUTH=OAUTHBEARER AUTH=XOAUTH2 ID] Ready", wire.Greeting);
        Assert.True(wire.Tls.SslProtocol is SslProtocols.Tls12 or SslProtocols.Tls13);
        var capability = await wire.CommandAsync("a", "CAPABILITY");
        Assert.Equal(["* CAPABILITY IMAP4rev1 LITERAL- SASL-IR AUTH=PLAIN AUTH=OAUTHBEARER AUTH=XOAUTH2 ID", "a OK CAPABILITY completed"], capability);
        Assert.Equal("b OK NOOP completed", Assert.Single(await wire.CommandAsync("b", "noop")));
        var logout = await wire.CommandAsync("c", "LOGOUT");
        Assert.StartsWith("* BYE ", logout[0]);
        Assert.Equal("c OK LOGOUT completed", logout[1]);
        await wire.ClosedAsync();

        // A client that speaks in clear gets no IMAP answer: there is no cleartext service.
        using var plain = new TcpClient();
        await plain.ConnectAsync(IPAddress.Loopback, ImapWorld.PortOf(host));
        await plain.GetStream().WriteAsync("a CAPABILITY\r\n"u8.ToArray());
        var answer = new byte[256];
        var length = 0;
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            int read;
            while (length < answer.Length && (read = await plain.GetStream().ReadAsync(answer.AsMemory(length), patience.Token)) > 0)
                length += read;
        }
        catch (IOException) { }
        Assert.DoesNotContain("IMAP", System.Text.Encoding.ASCII.GetString(answer, 0, length));
    }

    [Theory]
    [InlineData("no-auth-database", "ConnectionStrings:PostgresMailAuth")]
    [InlineData("no-access-database", "ConnectionStrings:PostgresMailAccess")]
    [InlineData("auth-role-with-more", "PostgresMailAuth")]
    [InlineData("access-role-with-more", "PostgresMailAccess")]
    [InlineData("roles-swapped", "role")]
    [InlineData("no-content-storage", "ContentStorage:Mode")]
    [InlineData("no-host-name", "MailPlatform:ImapHostName")]
    [InlineData("production-without-certificate", "needs a certificate")]
    [InlineData("certificate-for-another-usage", "needs a certificate")]
    [InlineData("production-short-idle", "Imap:IdleTimeoutSeconds")]
    [InlineData("no-buffer-directory", "Imap:BufferDirectory")]
    public async Task A_role_that_could_not_do_its_work_safely_does_not_start(string fault, string reason)
    {
        await using var world = await WorldAsync();
        var settings = world.Settings();
        var environment = "Testing";
        switch (fault)
        {
            case "no-auth-database": settings["ConnectionStrings:PostgresMailAuth"] = null; break;
            case "no-access-database": settings["ConnectionStrings:PostgresMailAccess"] = null; break;
            case "auth-role-with-more": await world.Lab.ExecuteAsync($"GRANT SELECT ON tenants TO {Role(world.AuthRole)}"); break;
            case "access-role-with-more": await world.Lab.ExecuteAsync($"GRANT SELECT ON mail_aliases TO {Role(world.AccessRole)}"); break;
            case "roles-swapped": settings["ConnectionStrings:PostgresMailAuth"] = world.AccessRole; break;
            case "no-content-storage": settings["ContentStorage:Mode"] = null; break;
            case "no-host-name": settings["MailPlatform:ImapHostName"] = null; break;
            case "production-without-certificate": environment = "Production"; settings["Certificates:Enabled"] = "false"; break;
            case "certificate-for-another-usage":
                environment = "Production";
                (settings["Certificates:Hosts:0:Usages"], settings["Certificates:Hosts:0:DefaultFor"]) = ("Mx", "Mx");
                break;
            case "production-short-idle": environment = "Production"; settings["Imap:IdleTimeoutSeconds"] = "600"; break;
            case "no-buffer-directory": settings["Imap:BufferDirectory"] = "/nonexistent/imap"; break;
        }
        if (environment == "Production") settings["ContentStorage:Local:AllowInProduction"] = "true";
        if (environment == "Production") settings["Imap:Port"] = "29930";
        if (environment == "Production") settings["Imap:HealthPort"] = "29931";
        if (environment == "Production") settings["Imap:AuthenticationFailureDelayMilliseconds"] = null;
        await using var host = Host(settings, environment);
        var failure = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains(reason, failure.ToString());
    }

    private static string Role(string connection) => new Npgsql.NpgsqlConnectionStringBuilder(connection).Username!;

    [Fact]
    public async Task A_role_without_a_certificate_outside_production_starts_but_cannot_shake_hands()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Certificates:Enabled", "false"));
        await Assert.ThrowsAnyAsync<Exception>(() => world.WireAsync(host));
    }

    [Theory]
    [InlineData("imap", "Imap__HealthPort", 9001)]
    [InlineData("IMAP", null, 8081)]
    [InlineData("mx", "Mx__HealthPort", 9001)]
    [InlineData(null, "Mx__HealthPort", 9001)]
    public void The_health_probe_asks_the_port_of_the_role(string? role, string? variable, int port) =>
        Assert.Equal(port, HealthProbe.Port(name => name == "MailHost__Role" ? role : name == variable ? "9001" : null));

    [Fact]
    public async Task Connections_are_bounded_per_source()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:MaximumConnectionsPerSource", "2"));
        await using var first = await world.WireAsync(host);
        await using var second = await world.WireAsync(host);
        await Assert.ThrowsAnyAsync<Exception>(() => world.WireAsync(host));
        Assert.Equal("a OK NOOP completed", Assert.Single(await second.CommandAsync("a", "NOOP")));
    }

    [Fact]
    public async Task Stopping_says_goodbye_to_waiting_and_idling_sessions()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = host.CreateClient();
        await using var waiting = await world.WireAsync(host);
        await using var idling = await world.SignedInAsync(host);
        await idling.RunAsync("SELECT INBOX");
        Assert.StartsWith("+", (await idling.CommandAsync("i", "IDLE"))[^1]);

        var stopping = host.Services.GetRequiredService<TcpListenerService>().StopAsync(CancellationToken.None);

        Assert.StartsWith("* BYE ", await waiting.ResponseAsync());
        Assert.StartsWith("* BYE ", await idling.ResponseAsync());
        await waiting.ClosedAsync();
        await idling.ClosedAsync();
        await stopping.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
    }
}
