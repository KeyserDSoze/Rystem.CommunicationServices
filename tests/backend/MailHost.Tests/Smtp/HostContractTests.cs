using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Inbound;
using Rystem.CommunicationServices.Tests;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>The mx role as a process (004-FR-035, 007 host contract) and what stops it from starting.</summary>
[Collection("DKIM signing")]
public sealed class HostContractTests : MxHostFixture
{
    [Fact]
    public async Task A_disabled_host_is_alive_and_listens_for_no_mail()
    {
        await using var host = Host(new() { ["MailHost:Role"] = "mx" });
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Null(host.Services.GetService<TcpListenerService>());
    }

    [Fact]
    public async Task An_enabled_host_greets_and_reports_ready_while_its_database_answers()
    {
        await using var lab = await LabAsync();
        var database = await lab.Lab.RoleAsync(Functions);
        await using var host = Host(Settings(database));
        using var client = host.CreateClient();
        await using var wire = await ConnectAsync(host);
        Assert.Equal("220 mx.platform.test ESMTP", await wire.ReplyAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/health")).StatusCode);
        // Draining has its time before the process is stopped.
        var shutdown = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value.ShutdownTimeout;
        Assert.True(shutdown >= TimeSpan.FromSeconds(150));

        await lab.Lab.ExecuteAsync("ALTER TABLE email_domains RENAME TO unavailable_domains");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        await lab.Lab.ExecuteAsync("ALTER TABLE unavailable_domains RENAME TO email_domains");
    }

    [Fact]
    public async Task The_health_port_is_private_and_the_process_can_probe_itself()
    {
        await using var lab = await LabAsync();
        var settings = Settings(await lab.Lab.RoleAsync(Functions));
        var builder = WebApplication.CreateBuilder(
            [.. settings.Select(x => $"--{x.Key}={x.Value}"), "--environment=Testing"]);
        await using var app = MxApplication.Build(builder);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single().Replace("[::]", "127.0.0.1", StringComparison.Ordinal));
        Assert.Equal(0, await HealthProbe.RunAsync(address.Port));
        var mail = app.Services.GetRequiredService<TcpListenerService>();
        Assert.NotEqual(address.Port, mail.Endpoint!.Port);
        await app.StopAsync();
        Assert.False(mail.Accepting);
        Assert.Equal(1, await HealthProbe.RunAsync(address.Port));
    }

    [Theory]
    [InlineData("no-database", "ConnectionStrings:PostgresMx")]
    [InlineData("extra-grant", "The MX role requires only")]
    [InlineData("delivery-role", "The MX role requires only")]
    [InlineData("production-without-certificate", "needs a certificate")]
    [InlineData("certificate-for-another-usage", "needs a certificate")]
    public async Task A_host_that_could_not_do_its_work_safely_does_not_start(string fault, string reason)
    {
        await using var lab = await LabAsync();
        var database = await lab.Lab.RoleAsync(Functions);
        var environment = "Testing";
        using var authority = new SyntheticAuthority();
        var folder = Directory.CreateTempSubdirectory("rystem-mx-").FullName;
        var settings = Settings(database);
        switch (fault)
        {
            case "no-database": settings["ConnectionStrings:PostgresMx"] = null; break;
            case "extra-grant":
                await lab.Lab.ExecuteAsync($"GRANT SELECT ON tenants TO {new NpgsqlConnectionStringBuilder(database).Username}");
                break;
            case "delivery-role": settings["ConnectionStrings:PostgresMx"] = lab.HostConnection; break;
            case "production-without-certificate":
                environment = "Production";
                (settings["Mx:Port"], settings["Mx:HealthPort"]) = (Free(), Free());
                break;
            case "certificate-for-another-usage":
                environment = "Production";
                (settings["Mx:Port"], settings["Mx:HealthPort"]) = (Free(), Free());
                Certificate(settings, authority, folder, "Web");
                break;
        }
        try
        {
            await using var host = Host(settings, environment);
            Assert.Contains(reason, Assert.ThrowsAny<Exception>(() => host.CreateClient()).ToString());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task In_production_it_starts_with_an_operator_certificate_and_offers_STARTTLS()
    {
        await using var lab = await LabAsync();
        using var authority = new SyntheticAuthority();
        var folder = Directory.CreateTempSubdirectory("rystem-mx-").FullName;
        try
        {
            var settings = Settings(await lab.Lab.RoleAsync(Functions));
            (settings["Mx:Port"], settings["Mx:HealthPort"]) = (Free(), Free());
            Certificate(settings, authority, folder, "Mx");
            await using var host = Host(settings, "Production");
            using var client = host.CreateClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
            await using var wire = await ConnectAsync(host);
            await wire.ReplyAsync();
            Assert.Contains("STARTTLS", await wire.CommandAsync("EHLO client.example"));
            await wire.CommandAsync("STARTTLS");
            await wire.SecureAsync(authority.Root);
            Assert.StartsWith("250", await wire.CommandAsync("EHLO client.example"));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void Certificate(Dictionary<string, string?> settings, SyntheticAuthority authority, string folder, string usage)
    {
        var (certificate, key) = authority.Write(folder, SmtpServer.Name);
        settings["Certificates:Enabled"] = "true";
        settings["Certificates:Hosts:0:HostName"] = SmtpServer.Name;
        settings["Certificates:Hosts:0:Usages"] = usage;
        settings["Certificates:Hosts:0:DefaultFor"] = usage;
        settings["Certificates:Hosts:0:CertificatePath"] = certificate;
        settings["Certificates:Hosts:0:KeyPath"] = key;
    }

    private static string Free()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port.ToString();
    }
}
