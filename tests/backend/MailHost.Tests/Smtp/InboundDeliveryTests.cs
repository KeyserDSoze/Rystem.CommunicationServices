using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>Mail:Mode Full end to end over loopback: who is accepted, what is refused and what reaches a mailbox
/// (004-AC-01 to AC-04, AC-08 to AC-10, 008-US-01).</summary>
public sealed class InboundDeliveryTests : MxHostFixture
{
    private const string Sender = "bob@sender.test";
    private readonly FakeDns dns = new FakeDns()
        .Txt("sender.test", "v=spf1 ip4:127.0.0.1 -all").Txt("_dmarc.sender.test", "v=DMARC1; p=reject")
        .Ptr("1.0.0.127.in-addr.arpa", "out.sender.test");

    private sealed record World(MailLab Lab, WebApplicationFactory<Program> Host, FakeClamd Clamd, Guid Tenant, Guid Domain,
        Guid Anna, Guid Info) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Clamd.DisposeAsync();
            await Lab.DisposeAsync();
        }

        public Task<long> CountAsync(string sql) => Lab.ScalarAsync<long>(sql);
        public Task<long> EntriesAsync() => CountAsync("SELECT count(*) FROM mail_entries");

        public async Task<string> StoredAsync()
        {
            await using var command = Lab.Owner.CreateCommand(
                "SELECT tenant_id, id, length, sha256, envelope FROM mail_content WHERE stored");
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var reference = new ContentReference(new(reader.GetGuid(0), reader.GetGuid(1)), reader.GetInt64(2),
                reader.GetString(3), (byte[])reader[4]);
            await using var content = await Lab.Content.OpenReadAsync(reference, 0, CancellationToken.None);
            using var text = new StreamReader(content, Encoding.Latin1);
            return await text.ReadToEndAsync();
        }

        public async Task<Wire> OfferAsync(string sender, params string[] recipients)
        {
            var wire = await ConnectAsync(Host);
            await wire.ReplyAsync();
            await wire.CommandAsync("EHLO out.sender.test");
            Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{sender}>"));
            foreach (var recipient in recipients) Assert.StartsWith("250 ", await wire.CommandAsync($"RCPT TO:<{recipient}>"));
            return wire;
        }

        public async Task<string> SendAsync(string message, string sender = Sender, params string[] recipients)
        {
            await using var wire = await OfferAsync(sender, recipients.Length == 0 ? ["anna@mail.test"] : recipients);
            Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
            await wire.SendAsync(message + ".\r\n");
            return await wire.ReplyAsync();
        }
    }

    private static string Message(string headers = "", string from = "Bob <bob@sender.test>", string body = "Plain body.\r\n") =>
        headers + $"From: {from}\r\nTo: anna@mail.test\r\nSubject: Hello\r\n\r\n{body}";

    private Dictionary<string, string?> FullSettings(MailLab lab, string role, int clamd)
    {
        var settings = Settings(role);
        settings["Mx:Mode"] = "Full";
        settings["Mx:PostmasterAddress"] = "postmaster@mail.test";
        settings["Mx:BlockLists:0"] = "bl.test";
        settings["ContentStorage:Mode"] = "Local";
        settings["ContentStorage:Local:Path"] = lab.Folder;
        settings["ContentStorage:Encryption:ActiveKeyId"] = "k1";
        settings["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(lab.Key);
        settings["ContentScanner:Clamd:Host"] = "127.0.0.1";
        settings["ContentScanner:Clamd:Port"] = clamd.ToString();
        return settings;
    }

    private async Task<World> WorldAsync(ILoggerProvider? log = null)
    {
        var lab = await MailLabAsync();
        var tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        var anna = await lab.MailboxAsync(tenant, domain, "anna@mail.test");
        var info = await lab.MailboxAsync(tenant, domain, "info@mail.test");
        await lab.ReceiveAsync(tenant, domain, "mail.test", info);
        var role = await lab.RoleAsync("rystem_mx", "mx_mailboxes");
        var clamd = new FakeClamd("stream: OK");
        var host = Host(FullSettings(lab, role, clamd.Port), log: log)
            .WithWebHostBuilder(x => x.ConfigureTestServices(s => s.AddSingleton<IDnsLookup>(dns)));
        _ = host.Services;
        return new(lab, host, clamd, tenant, domain, anna, info);
    }

    [Fact]
    public async Task Mail_from_an_ordinary_client_reaches_the_mailbox_with_the_trace_of_this_server()
    {
        await using var world = await WorldAsync();
        var message = new MimeMessage
        {
            Subject = "Meeting notes",
            Body = new TextPart("plain") { Text = "See you Monday." }
        };
        message.From.Add(new MailboxAddress("Bob", Sender));
        message.To.Add(new MailboxAddress("Anna", "anna@mail.test"));
        using (var client = new SmtpClient { LocalDomain = "out.sender.test" })
        {
            await client.ConnectAsync("127.0.0.1", PortOf(world.Host), SecureSocketOptions.None);
            await client.SendAsync(message);
            await client.DisconnectAsync(true);
        }

        Assert.Equal(1L, await world.CountAsync($"""
            SELECT count(*) FROM mail_entries e JOIN mail_folders f ON f.id=e.folder_id
            WHERE e.mailbox_id='{world.Anna}' AND f.name='INBOX' AND e.subject='Meeting notes'
            """));
        Assert.Equal(1L, await world.CountAsync("SELECT count(*) FROM mail_inbound_log WHERE spf='pass' AND dmarc='pass' AND scanned AND NOT junk"));
        var stored = await world.StoredAsync();
        Assert.StartsWith("Return-Path: <bob@sender.test>\r\nReceived: from out.sender.test ([127.0.0.1])\r\n\tby mx.platform.test with ESMTP id ", stored);
        Assert.Contains("\r\nAuthentication-Results: mx.platform.test;\r\n\tspf=pass smtp.mailfrom=sender.test;\r\n\tdkim=none;\r\n\tdmarc=pass header.from=sender.test\r\n", stored);
        Assert.Contains("See you Monday.", stored);
        // Nothing of it is in clear in the object store.
        var file = Assert.Single(Directory.GetFiles(world.Lab.Folder, "*", SearchOption.AllDirectories));
        Assert.Equal(-1, File.ReadAllBytes(file).AsSpan().IndexOf("Monday"u8));
    }

    [Fact]
    public async Task A_result_written_in_our_name_by_someone_else_is_removed()
    {
        await using var world = await WorldAsync();
        Assert.StartsWith("250 ", await world.SendAsync(Message(
            "Authentication-Results: mx.platform.test;\r\n\tdkim=pass header.d=bank.test\r\nAuthentication-Results: relay.example; none\r\n")));
        var stored = await world.StoredAsync();
        Assert.DoesNotContain("bank.test", stored);
        Assert.Contains("Authentication-Results: relay.example; none", stored);
        Assert.Contains("From: Bob <bob@sender.test>\r\n", stored);
    }

    [Fact]
    public async Task Aliases_catch_all_and_postmaster_deliver_once_to_each_mailbox()
    {
        await using var world = await WorldAsync();
        var sales = Guid.NewGuid();
        await world.Lab.ExecuteAsync($"""
            INSERT INTO mail_aliases(tenant_id,id) VALUES ('{world.Tenant}','{sales}');
            INSERT INTO mail_alias_targets(tenant_id,alias_id,mailbox_id) VALUES ('{world.Tenant}','{sales}','{world.Anna}'),('{world.Tenant}','{sales}','{world.Info}');
            INSERT INTO mail_addresses(address,tenant_id,domain_id,alias_id) VALUES ('sales@mail.test','{world.Tenant}','{world.Domain}','{sales}');
            UPDATE mail_inbound_domains SET catch_all_mailbox_id='{world.Anna}';
            """);
        Assert.StartsWith("250 ", await world.SendAsync(Message(), Sender, "sales@mail.test", "anna@mail.test", "whoever@mail.test"));
        Assert.Equal(2L, await world.EntriesAsync());
        // A null sender is checked by the name the client gave.
        dns.Txt("out.sender.test", "v=spf1 ip4:127.0.0.1 -all");
        Assert.StartsWith("250 ", await world.SendAsync(Message(), "", "Postmaster"));
        Assert.Equal(2L, await world.CountAsync($"SELECT count(*) FROM mail_entries WHERE mailbox_id='{world.Info}'"));
    }

    [Fact]
    public async Task Only_addresses_of_this_server_are_accepted()
    {
        await using var world = await WorldAsync();
        var other = await world.Lab.TenantAsync("Other");
        var domain = await world.Lab.DomainAsync(other, "other.test");
        var box = await world.Lab.MailboxAsync(other, domain, "carl@other.test");
        await world.Lab.ReceiveAsync(other, domain, "other.test", box);
        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET quota_messages=1, message_count=1 WHERE id='{world.Info}'");
        await using var wire = await world.OfferAsync(Sender, "anna@mail.test");
        Assert.StartsWith("550 5.7.1 ", await wire.CommandAsync("RCPT TO:<someone@elsewhere.example>"));
        Assert.StartsWith("550 5.1.1 ", await wire.CommandAsync("RCPT TO:<nobody@mail.test>"));
        Assert.StartsWith("452 4.2.2 ", await wire.CommandAsync("RCPT TO:<info@mail.test>"));
        Assert.StartsWith("452 4.5.3 ", await wire.CommandAsync("RCPT TO:<carl@other.test>"));
        await world.Lab.ExecuteAsync($"UPDATE mail_mailboxes SET enabled=false WHERE id='{world.Anna}'");
        Assert.StartsWith("550 5.2.1 ", await wire.CommandAsync("RCPT TO:<anna@mail.test>"));
        // What was accepted before the mailbox was disabled delivers nothing.
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
        await wire.SendAsync(Message() + ".\r\n");
        Assert.StartsWith("451 4.3.0 ", await wire.ReplyAsync());
        Assert.Equal(0L, await world.EntriesAsync());
    }

    [Fact]
    public async Task A_report_address_is_never_mixed_with_mailboxes()
    {
        await using var world = await WorldAsync();
        const string report = "b+0123456789abcdef0123456789abcdef@bounce.mail.test";
        await using var reports = await world.OfferAsync("", report);
        Assert.StartsWith("452 4.5.3 ", await reports.CommandAsync("RCPT TO:<anna@mail.test>"));
        await using var mail = await world.OfferAsync("", "anna@mail.test");
        Assert.StartsWith("452 4.5.3 ", await mail.CommandAsync($"RCPT TO:<{report}>"));
        // A report of nothing this server knows is taken and reaches no mailbox.
        Assert.StartsWith("250 ", await world.SendAsync(Message(), "", report));
        Assert.Equal(0L, await world.EntriesAsync());
    }

    [Theory]
    [InlineData("From: a@sender.test\r\nFrom: b@sender.test\r\nSubject: x\r\n\r\nx\r\n", "554 5.6.0 ")]
    [InlineData("Subject: x\r\n\r\nx\r\n", "554 5.6.0 ")]
    [InlineData("Delivered-To: anna@mail.test\r\nFrom: bob@sender.test\r\n\r\nx\r\n", "554 5.4.6 ")]
    public async Task A_message_that_is_malformed_or_going_round_is_refused(string message, string reply)
    {
        await using var world = await WorldAsync();
        Assert.StartsWith(reply, await world.SendAsync(message));
        Assert.Equal(0L, await world.CountAsync("SELECT count(*) FROM mail_content"));
    }

    [Fact]
    public async Task The_policy_of_the_sender_domain_decides_and_may_be_softened_by_the_organization()
    {
        await using var world = await WorldAsync();
        // Not signed, and sent from an address the domain does not authorize.
        dns.Remove("sender.test", DnsRecordType.Txt);
        dns.Txt("sender.test", "v=spf1 ip4:192.0.2.1 -all");
        Assert.StartsWith("550 5.7.1 ", await world.SendAsync(Message()));
        Assert.Equal(0L, await world.CountAsync("SELECT count(*) FROM mail_content"));
        await world.Lab.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,dmarc_reject_to_junk) VALUES ('{world.Tenant}',true)");
        Assert.StartsWith("250 ", await world.SendAsync(Message()));
        Assert.Equal(1L, await world.CountAsync("SELECT count(*) FROM mail_inbound_log WHERE junk AND spf='fail' AND dmarc='fail'"));

        dns.Remove("_dmarc.sender.test", DnsRecordType.Txt);
        dns.Txt("_dmarc.sender.test", "v=DMARC1; p=quarantine");
        Assert.StartsWith("250 ", await world.SendAsync(Message()));
        Assert.Equal(2L, await world.CountAsync("SELECT count(*) FROM mail_entries e JOIN mail_folders f ON f.id=e.folder_id WHERE f.name='Junk'"));

        dns.Unavailable.Add(("_dmarc.sender.test", DnsRecordType.Txt));
        Assert.StartsWith("451 4.4.3 ", await world.SendAsync(Message()));
        Assert.Equal(2L, await world.EntriesAsync());
    }

    [Fact]
    public async Task Malware_and_an_unavailable_scanner_are_refused_when_scanning_is_required()
    {
        await using var world = await WorldAsync();
        world.Clamd.Answer = "stream: Win.Test.EICAR_HDB-1 FOUND";
        Assert.StartsWith("550 5.7.1 ", await world.SendAsync(Message()));
        world.Clamd.Answer = "INSTREAM size limit exceeded. ERROR";
        Assert.StartsWith("451 4.7.1 ", await world.SendAsync(Message()));
        Assert.Equal(0L, await world.CountAsync("SELECT count(*) FROM mail_content"));
        Assert.Empty(Directory.GetFiles(world.Lab.Folder, "*", SearchOption.AllDirectories));
        await world.Lab.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,malware_scan) VALUES ('{world.Tenant}',0)");
        Assert.StartsWith("250 ", await world.SendAsync(Message()));
        Assert.Equal(1L, await world.CountAsync("SELECT count(*) FROM mail_inbound_log WHERE NOT scanned"));
    }

    [Fact]
    public async Task Size_and_rate_limits_of_the_organization_are_kept()
    {
        await using var world = await WorldAsync();
        await world.Lab.ExecuteAsync($"INSERT INTO mail_settings(tenant_id,max_message_bytes,accept_per_minute) VALUES ('{world.Tenant}',1048576,1)");
        await using (var wire = await ConnectAsync(world.Host))
        {
            await wire.ReplyAsync();
            Assert.Contains("250-SIZE 75497472\n", await wire.CommandAsync("EHLO out.sender.test"));
            await wire.CommandAsync($"MAIL FROM:<{Sender}> SIZE=2000000");
            Assert.StartsWith("552 5.3.4 ", await wire.CommandAsync("RCPT TO:<anna@mail.test>"));
        }
        var large = string.Concat(Enumerable.Repeat(new string('x', 998) + "\r\n", 1100));
        Assert.StartsWith("552 5.3.4 ", await world.SendAsync(Message(body: large)));
        Assert.StartsWith("250 ", await world.SendAsync(Message()));
        Assert.StartsWith("451 4.7.1 ", await world.SendAsync(Message()));
        Assert.Equal(1L, await world.EntriesAsync());
    }

    [Fact]
    public async Task Nothing_is_accepted_that_could_not_be_stored()
    {
        await using var world = await WorldAsync();
        var blocked = Path.Combine(world.Lab.Folder, "content");
        await File.WriteAllTextAsync(blocked, "a file where the folder should be");
        Assert.StartsWith("451 4.3.0 ", await world.SendAsync(Message()));
        File.Delete(blocked);
        await world.Lab.ExecuteAsync("REVOKE EXECUTE ON ALL FUNCTIONS IN SCHEMA " +
            "public FROM PUBLIC");
        await world.Lab.ExecuteAsync("ALTER TABLE mail_inbound_log ADD CONSTRAINT refuse CHECK (size < 0) NOT VALID");
        Assert.StartsWith("451 4.3.0 ", await world.SendAsync(Message()));
        Assert.Equal(0L, await world.EntriesAsync());
    }

    [Fact]
    public async Task A_listed_client_reaches_only_the_addresses_every_domain_must_answer()
    {
        await using var world = await WorldAsync();
        dns.A("1.0.0.127.bl.test", "127.0.0.2");
        await using var wire = await world.OfferAsync(Sender, "postmaster@mail.test");
        Assert.StartsWith("550 5.7.1 ", await wire.CommandAsync("RCPT TO:<anna@mail.test>"));
    }

    private sealed class Provider(CapturedLog log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => log;
        public void Dispose() { }
    }

    [Fact]
    public async Task Deliveries_that_succeed_and_fail_log_no_address_subject_or_content()
    {
        var log = new CapturedLog();
        await using var world = await WorldAsync(new Provider(log));
        const string message = "From: secret-author <bob@sender.test>\r\nTo: anna@mail.test\r\n" +
            "Subject: secret-subject\r\n\r\nsecret-body\r\n";
        Assert.StartsWith("250 ", await world.SendAsync(message));
        await using (var wire = await world.OfferAsync(Sender, "anna@mail.test"))
            Assert.StartsWith("550 ", await wire.CommandAsync("RCPT TO:<secret-nobody@mail.test>"));
        world.Clamd.Answer = "stream: Secret.Signature FOUND";
        Assert.StartsWith("550 ", await world.SendAsync(message));
        world.Clamd.Answer = "stream: OK";
        // A database that fails while it holds the addresses and the subject.
        await world.Lab.ExecuteAsync("ALTER TABLE mail_inbound_log ADD CONSTRAINT refuse CHECK (size < 0) NOT VALID");
        Assert.StartsWith("451 ", await world.SendAsync(message));
        await Task.Delay(200);

        var everything = string.Join('\n', log.Lines);
        foreach (var secret in new[] { "secret", "anna@", "bob@", "sender.test", "mail.test", "rystem_test" })
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(log.Lines, x => x.EndsWith("message answered 250.", StringComparison.Ordinal));
        Assert.Contains(log.Lines, x => x.EndsWith("message answered 451.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ContentStorage:Mode", null)]
    [InlineData("ContentStorage:Encryption:Keys:k1", "short")]
    public async Task Full_mode_refuses_to_start_without_what_it_needs(string key, string? value)
    {
        await using var lab = await MailLabAsync();
        var settings = FullSettings(lab, await lab.RoleAsync("rystem_mx", "mx_mailboxes"), 1);
        settings[key] = value;
        await using var host = Host(settings);
        Assert.Throws<InvalidOperationException>(() => host.Services);
    }

    [Fact]
    public async Task Full_mode_refuses_a_role_without_the_mailbox_functions_and_reports_readiness()
    {
        await using var lab = await MailLabAsync();
        await using (var narrow = Host(FullSettings(lab, await lab.RoleAsync("rystem_mx"), 1)))
            Assert.Throws<InvalidOperationException>(() => narrow.Services);
        await using var host = Host(FullSettings(lab, await lab.RoleAsync("rystem_mx", "mx_mailboxes"), 1));
        using var client = host.CreateClient();
        Assert.True((await client.GetAsync("/health/ready")).IsSuccessStatusCode);
    }
}
