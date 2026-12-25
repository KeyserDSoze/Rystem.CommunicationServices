using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class FileCertificateSourceTests : IDisposable
{
    private readonly SyntheticAuthority authority = new();
    private readonly string folder = Directory.CreateTempSubdirectory("rystem-tls-").FullName;

    public void Dispose()
    {
        authority.Dispose();
        Directory.Delete(folder, true);
    }

    private CertificateHost Host(string name, bool isDefault = false, string? certificate = null, string? key = null) =>
        new(name, [CertificateUsage.Mx], isDefault ? [CertificateUsage.Mx] : [],
            certificate ?? Path.Combine(folder, name + ".crt"), key ?? Path.Combine(folder, name + ".key"));

    private FileCertificateSource Source(params CertificateHost[] hosts) => new(hosts, TimeProvider.System);

    /// <summary>One handshake against the source; the name of the certificate the client was shown.</summary>
    private async Task<(string Subject, int Chain)> HandshakeAsync(ICertificateSource source, string? sni)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(accepted.GetStream());
            await tls.AuthenticateAsServerAsync(TlsServerOptions.Selection(source, CertificateUsage.Mx), null);
            await tls.WriteAsync("ok"u8.ToArray());
            var one = new byte[1];
            _ = await tls.ReadAsync(one);
        });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var (subject, chain) = ("", 0);
        await using (var stream = new SslStream(client.GetStream()))
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = sni ?? "",
                RemoteCertificateValidationCallback = (_, certificate, built, _) =>
                {
                    subject = certificate!.Subject;
                    // The intermediate came from the server; the root is the client's own.
                    chain = built!.ChainElements.Count;
                    using var check = new X509Chain();
                    check.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    check.ChainPolicy.CustomTrustStore.Add(authority.Root);
                    check.ChainPolicy.ExtraStore.AddRange(built.ChainPolicy.ExtraStore);
                    check.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return check.Build((X509Certificate2)certificate);
                }
            });
            var answer = new byte[2];
            await stream.ReadExactlyAsync(answer);
        }
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        return (subject, chain);
    }

    [Fact]
    public async Task The_named_host_is_served_and_no_or_unknown_name_gets_the_default()
    {
        authority.Write(folder, "mx.platform.test");
        authority.Write(folder, "mx2.platform.test");
        var source = Source(Host("mx.platform.test", isDefault: true), Host("mx2.platform.test"));

        Assert.Equal("CN=mx2.platform.test", (await HandshakeAsync(source, "mx2.platform.test")).Subject);
        Assert.Equal("CN=mx.platform.test", (await HandshakeAsync(source, "mx.platform.test")).Subject);
        Assert.Equal("CN=mx.platform.test", (await HandshakeAsync(source, "unknown.platform.test")).Subject);
        Assert.Equal("CN=mx.platform.test", (await HandshakeAsync(source, null)).Subject);
        Assert.Null(source.Select(CertificateUsage.Web, "mx.platform.test"));
    }

    [Fact]
    public async Task Replaced_files_are_served_after_a_refresh_and_a_bad_replacement_keeps_the_last_good_one()
    {
        var (certificate, key) = authority.Write(folder, "mx.platform.test");
        var source = Source(Host("mx.platform.test", isDefault: true));
        var first = source.Select(CertificateUsage.Mx, null)!;
        source.Refresh();
        Assert.Same(first, source.Select(CertificateUsage.Mx, null));

        authority.Write(folder, "mx.platform.test");
        source.Refresh();
        var second = source.Select(CertificateUsage.Mx, null)!;
        Assert.NotEqual(first.Generation, second.Generation);
        Assert.Equal("CN=mx.platform.test", (await HandshakeAsync(source, null)).Subject);

        foreach (var broken in new Action[]
        {
            () => File.WriteAllText(certificate, "garbage"),
            () => File.WriteAllText(key, authority.Issue(["mx.platform.test"]).KeyPem),
            () => authority.Write(folder, "mx.platform.test", "other.platform.test"),
            () => File.Delete(certificate)
        })
        {
            broken();
            source.Refresh();
            Assert.Equal(second.Generation, source.Select(CertificateUsage.Mx, null)!.Generation);
            var state = Assert.Single(source.States);
            Assert.NotNull(state.Error);
            Assert.Equal(second.Generation, state.Generation);
        }
        authority.Write(folder, "mx.platform.test");
        source.Refresh();
        Assert.Null(Assert.Single(source.States).Error);
        Assert.NotEqual(second.Generation, source.Select(CertificateUsage.Mx, null)!.Generation);
    }

    [Fact]
    public void Nothing_loaded_selects_nothing_and_says_why()
    {
        var source = Source(Host("mx.platform.test", isDefault: true));
        Assert.Null(source.Select(CertificateUsage.Mx, "mx.platform.test"));
        Assert.Equal("unreadable", Assert.Single(source.States).Error);
    }

    [Fact]
    public void A_link_is_followed_only_inside_the_mounted_folder()
    {
        var mount = Directory.CreateDirectory(Path.Combine(folder, "mount")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(mount, "..data")).FullName;
        authority.Write(data, "mx.platform.test");
        foreach (var file in new[] { "mx.platform.test.crt", "mx.platform.test.key" })
            File.CreateSymbolicLink(Path.Combine(mount, file), Path.Combine("..data", file));
        var host = Host("mx.platform.test", true, Path.Combine(mount, "mx.platform.test.crt"),
            Path.Combine(mount, "mx.platform.test.key"));
        Assert.NotNull(Source(host).Select(CertificateUsage.Mx, null));

        authority.Write(folder, "mx.platform.test");
        File.Delete(Path.Combine(mount, "mx.platform.test.key"));
        File.CreateSymbolicLink(Path.Combine(mount, "mx.platform.test.key"), Path.Combine(folder, "mx.platform.test.key"));
        var escaped = Source(host);
        Assert.Null(escaped.Select(CertificateUsage.Mx, null));
        Assert.Equal("unreadable", Assert.Single(escaped.States).Error);
    }
}
