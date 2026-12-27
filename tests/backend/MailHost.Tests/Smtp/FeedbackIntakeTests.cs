using System.Net;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.Tests;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>From a delivery to its bounce over SMTP (004-AC-15, 002-AC-16), and the preflight probe of the bounce
/// host against the listener that will answer it in production.</summary>
[Collection("DKIM signing")]
public sealed class FeedbackIntakeTests : MxHostFixture
{
    private sealed class Outside : IPreflightEnvironment
    {
        public Task<IPAddress?> EgressAddressAsync(IPAddress local, CancellationToken ct) => Task.FromResult<IPAddress?>(null);
        public Task<bool> CanSignAsync(SigningSample sample, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    public async Task The_preflight_probe_of_the_bounce_host_passes_against_the_listener()
    {
        await using var lab = await LabAsync();
        await using var host = Host(Settings(await lab.Lab.RoleAsync(Functions)));
        using var client = host.CreateClient();
        var dns = new FakeDns().A("mx.platform.test", "127.0.0.1");
        var network = new DirectNetwork(PortOf(host), true, [], DirectTimeouts.Default);
        var assignment = new PreflightAssignment(Guid.NewGuid(), 0, 0, IPAddress.Parse("93.184.215.14"), IPAddress.Loopback,
            DirectLab.Ehlo, true, "mx.platform.test", "spf.platform.test", "bounce", [], [], null);

        var results = await new PreflightRunner(dns, network, new Outside()).RunAsync(assignment, CancellationToken.None);

        var bounce = Assert.Single(results, x => x.Check == PreflightCheck.BounceHost);
        Assert.Equal((PreflightOutcome.Passed, "accepted"), (bounce.Outcome, bounce.Code));
    }

    [Fact]
    public async Task A_delivery_that_is_refused_later_comes_back_as_a_bounce_and_suppresses_the_address()
    {
        await using var lab = await LabAsync();
        var message = await lab.Lab.EnqueueAsync("one", "first@example.org");
        await lab.Service(new ScriptedTransport()).RunOnceAsync(CancellationToken.None);
        var returnPath = ReturnPathAddress.Format(await lab.Lab.ScalarAsync<Guid>(
            "SELECT return_path_token FROM email_outbox_deliveries"), "bounce", "mail.test");

        using var authority = new SyntheticAuthority();
        var folder = Directory.CreateTempSubdirectory("rystem-mx-").FullName;
        try
        {
            var settings = Settings(await lab.Lab.RoleAsync(Functions));
            var (certificate, key) = authority.Write(folder, SmtpServer.Name);
            settings["Certificates:Enabled"] = "true";
            settings["Certificates:Hosts:0:HostName"] = SmtpServer.Name;
            settings["Certificates:Hosts:0:Usages"] = "Mx";
            settings["Certificates:Hosts:0:DefaultFor"] = "Mx";
            settings["Certificates:Hosts:0:CertificatePath"] = certificate;
            settings["Certificates:Hosts:0:KeyPath"] = key;
            await using var host = Host(settings);
            using var client = host.CreateClient();

            await using var wire = await ConnectAsync(host);
            await wire.ReplyAsync();
            await wire.CommandAsync("EHLO mx.example.org");
            await wire.CommandAsync("STARTTLS");
            await wire.SecureAsync(authority.Root);
            await wire.CommandAsync("EHLO mx.example.org");
            Assert.StartsWith("250 ", await wire.CommandAsync("MAIL FROM:<> BODY=8BITMIME"));
            Assert.StartsWith("550 5.1.1 ", await wire.CommandAsync("RCPT TO:<someone@mail.test>"));
            Assert.StartsWith("250 ", await wire.CommandAsync($"RCPT TO:<{returnPath}>"));
            Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
            var report = Encoding.UTF8.GetString(SyntheticDsn.Postfix(returnPath, SyntheticDsn.Group("first@example.org")));
            await wire.SendAsync(Encoding.UTF8.GetBytes(report.Replace("\n.", "\n..", StringComparison.Ordinal) + ".\r\n"));
            Assert.StartsWith("250 2.0.0 ", await wire.ReplyAsync());
        }
        finally { Directory.Delete(folder, true); }

        // Recorded before the answer was given.
        Assert.Equal("2", await lab.Lab.ScalarAsync<string>(
            $"SELECT kind::text FROM email_recipient_bounces WHERE message_id='{message}'"));
        Assert.Equal("first@example.org", await lab.Lab.ScalarAsync<string>("SELECT address FROM email_recipient_suppressions"));
        Assert.Equal(OutboxEnqueueStatus.RecipientSuppressed, (await lab.Lab.SubmitAsync("again", "first@example.org")).Status);
        Assert.Equal(1L, await lab.Lab.ScalarAsync<long>(
            $"SELECT count(*) FROM email_events WHERE type = 'email.bounced' AND message_id = '{message}'"));
    }

    [Fact]
    public async Task A_signed_complaint_sent_to_fbl_suppresses_the_address()
    {
        await using var lab = await LabAsync();
        var message = await lab.Lab.EnqueueAsync("one", "first@example.org");
        await lab.Service(new ScriptedTransport()).RunOnceAsync(CancellationToken.None);
        using var provider = new FeedbackSigner();
        var dns = provider.Publish(new FakeDns());
        await lab.Lab.ExecuteAsync($"UPDATE email_direct_settings SET feedback_providers=ARRAY['{provider.Domain}']");

        await using var host = Host(Settings(await lab.Lab.RoleAsync(Functions)),
            services: services => services.AddSingleton<IDnsLookup>(dns));
        using var client = host.CreateClient();
        await using var wire = await ConnectAsync(host);
        await wire.ReplyAsync();
        await wire.CommandAsync("EHLO sender.isp.test");
        Assert.StartsWith("250 ", await wire.CommandAsync("MAIL FROM:<feedback@arf.mail.yahoo.com>"));
        Assert.StartsWith("550 5.1.1 ", await wire.CommandAsync("RCPT TO:<fbl@bounce.mail.test>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<fbl@mx.platform.test>"));
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
        var report = provider.Sign(SyntheticArf.Named("fbl@mx.platform.test", SyntheticArf.Original(message)));
        await wire.SendAsync(Encoding.ASCII.GetString(report) + ".\r\n");
        Assert.StartsWith("250 2.0.0 ", await wire.ReplyAsync());

        Assert.Equal("first@example.org", await lab.Lab.ScalarAsync<string>(
            "SELECT address FROM email_recipient_suppressions WHERE complaint"));
        Assert.Equal("0:complaint", await lab.Lab.ScalarAsync<string>(
            $"SELECT recipient_index || ':' || reason FROM email_events WHERE type = 'email.complained' AND message_id = '{message}'"));
        Assert.Equal(OutboxEnqueueStatus.RecipientSuppressed, (await lab.Lab.SubmitAsync("again", "first@example.org")).Status);
    }
}
