using System.Security.Authentication;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

public sealed class StartTlsTests
{
    [Fact]
    public async Task The_upgrade_forgets_everything_said_before_it()
    {
        await using var server = await SmtpServer.StartAsync(tls: true);
        await using var wire = await server.GreetedAsync();
        Assert.EndsWith("\n250 STARTTLS", await wire.CommandAsync("EHLO client.example"));
        await wire.CommandAsync("MAIL FROM:<>");
        Assert.StartsWith("220 2.0.0 ", await wire.CommandAsync("STARTTLS"));
        var tls = await wire.SecureAsync(server.Root);
        Assert.True(tls.SslProtocol is SslProtocols.Tls12 or SslProtocols.Tls13);
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.DoesNotContain("STARTTLS", await wire.CommandAsync("EHLO client.example"));
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("RCPT TO:<a@mail.test>"));
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("STARTTLS"));
        Assert.StartsWith("250 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.True(server.Handler.Envelopes.Last().Secured);
    }

    [Theory]
    [InlineData("STARTTLS\r\nMAIL FROM:<>\r\n")]
    [InlineData("STARTTLS\r\nX")]
    public async Task Plaintext_after_STARTTLS_is_never_read(string input)
    {
        await using var server = await SmtpServer.StartAsync(tls: true);
        await using var wire = await server.GreetedAsync();
        await wire.SendAsync(input);
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Envelopes);
    }

    [Fact]
    public async Task A_client_without_SNI_gets_the_default_certificate()
    {
        await using var server = await SmtpServer.StartAsync(tls: true);
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("STARTTLS");
        var tls = await wire.SecureAsync(server.Root, sni: null);
        Assert.Equal("CN=" + SmtpServer.Name, tls.RemoteCertificate!.Subject);
    }

    [Fact]
    public async Task A_failed_handshake_ends_the_connection()
    {
        await using var server = await SmtpServer.StartAsync(tls: true);
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("STARTTLS");
        await wire.SendAsync("MAIL FROM:<>\r\n");
        // At most a TLS alert, never an SMTP reply.
        Assert.DoesNotContain("250", await wire.ReplyAsync());
        Assert.Empty(server.Handler.Envelopes);
    }

    [Fact]
    public async Task Without_a_certificate_STARTTLS_is_not_offered()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.ConnectAsync();
        await wire.ReplyAsync();
        Assert.DoesNotContain("STARTTLS", await wire.CommandAsync("EHLO client.example"));
        Assert.StartsWith("502 5.5.1 ", await wire.CommandAsync("STARTTLS"));
    }

    [Fact]
    public async Task STARTTLS_takes_no_argument()
    {
        await using var server = await SmtpServer.StartAsync(tls: true);
        await using var wire = await server.GreetedAsync();
        Assert.StartsWith("501 5.5.4 ", await wire.CommandAsync("STARTTLS now"));
    }
}
