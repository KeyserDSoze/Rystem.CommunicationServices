using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Inbound;
using Rystem.CommunicationServices.MailHost.Tests.Imap;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.MailHost.Tests.Submission;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Hosting;

/// <summary>A listener that is one of several behind a load balancer: what an orchestrator and an autoscaler ask it.</summary>
[Collection("DKIM signing")]
public sealed class MxReplicaTests : MxHostFixture
{
    [Fact]
    public async Task A_draining_listener_stays_alive_and_reports_not_ready()
    {
        await using var lab = await LabAsync();
        var settings = Settings(await lab.Lab.RoleAsync(Functions));
        var builder = WebApplication.CreateBuilder(
            [.. settings.Select(x => $"--{x.Key}={x.Value}"), "--environment=Testing"]);
        await using var app = MxApplication.Build(builder);
        await app.StartAsync();
        var health = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single().Replace("[::]", "127.0.0.1", StringComparison.Ordinal));
        using var client = new HttpClient { BaseAddress = health, Timeout = TimeSpan.FromSeconds(5) };
        var mail = app.Services.GetRequiredService<TcpListenerService>();
        var connection = new System.Net.Sockets.TcpClient();
        await connection.ConnectAsync(IPAddress.Loopback, mail.Endpoint!.Port);
        var wire = new Wire(connection);
        Assert.StartsWith("220 ", await wire.ReplyAsync());

        var stopped = Task.Run(async () => await app.StopAsync());
        while (mail.Accepting) await Task.Delay(20);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        }
        finally
        {
            await wire.DisposeAsync();
            await stopped;
        }
    }

    [Fact]
    public async Task An_mx_listener_tells_the_autoscaler_how_many_connections_are_open()
    {
        await using var lab = await LabAsync();
        var settings = Settings(await lab.Lab.RoleAsync(Functions));
        settings["Scaling:MetricsEnabled"] = "true";
        await using var host = Host(settings);
        using var client = host.CreateClient();
        await using var first = await ConnectAsync(host);
        await first.ReplyAsync();
        await using var second = await ConnectAsync(host);
        await second.ReplyAsync();

        var text = await client.GetStringAsync("/metrics/scaling");

        Assert.Contains("# TYPE rystem_connections_open gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("\nrystem_connections_open 2\n", text, StringComparison.Ordinal);
        Assert.Contains("\nrystem_connections_maximum 500\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scaling_figures_are_off_unless_asked_for()
    {
        await using var lab = await LabAsync();
        await using var host = Host(Settings(await lab.Lab.RoleAsync(Functions)));
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/metrics/scaling")).StatusCode);
    }
}

[Collection("DKIM signing")]
public sealed class ImapReplicaTests : ImapHostFixture
{
    [Fact]
    public async Task An_imap_listener_tells_the_autoscaler_how_many_connections_are_open()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Scaling:MetricsEnabled", "true"));
        using var client = host.CreateClient();
        await using var wire = await world.SignedInAsync(host);

        var text = await client.GetStringAsync("/metrics/scaling");

        Assert.Contains("\nrystem_connections_open 1\n", text, StringComparison.Ordinal);
        Assert.Contains("\nrystem_connections_maximum 2000\n", text, StringComparison.Ordinal);
    }
}

[Collection("DKIM signing")]
public sealed class SubmissionReplicaTests : SubmissionHostFixture
{
    [Fact]
    public async Task A_submission_listener_counts_the_connections_of_both_ports()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Scaling:MetricsEnabled", "true"));
        using var client = host.CreateClient();
        await using var startTls = await world.ConnectAsync(host);
        await using var other = await world.ConnectAsync(host);

        var text = await client.GetStringAsync("/metrics/scaling");

        Assert.Contains("\nrystem_connections_open 2\n", text, StringComparison.Ordinal);
    }
}
