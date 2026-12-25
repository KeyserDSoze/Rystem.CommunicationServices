using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class CertificateConfigurationTests : IDisposable
{
    private readonly SyntheticAuthority authority = new();
    private readonly string folder = Directory.CreateTempSubdirectory("rystem-tls-").FullName;

    public void Dispose()
    {
        authority.Dispose();
        Directory.Delete(folder, true);
    }

    private static ServiceProvider Services(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddCertificateSource(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services.BuildServiceProvider();
    }

    private Dictionary<string, string?> Enabled(string certificate, string key) => new()
    {
        ["Certificates:Enabled"] = "true",
        ["Certificates:Hosts:0:HostName"] = "mx.platform.test",
        ["Certificates:Hosts:0:Usages"] = "Mx",
        ["Certificates:Hosts:0:DefaultFor"] = "Mx",
        ["Certificates:Hosts:0:CertificatePath"] = certificate,
        ["Certificates:Hosts:0:KeyPath"] = key,
        ["Certificates:ReloadSeconds"] = "1"
    };

    [Fact]
    public void Certificates_are_off_unless_enabled()
    {
        using var services = Services([]);
        Assert.Null(services.GetRequiredService<ICertificateSource>().Select(CertificateUsage.Mx, null));
        Assert.Empty(services.GetServices<IHostedService>());
    }

    [Fact]
    public async Task Enabled_files_are_loaded_and_reloaded_on_the_interval()
    {
        var (certificate, key) = authority.Write(folder, "mx.platform.test");
        using var services = Services(Enabled(certificate, key));
        var source = services.GetRequiredService<ICertificateSource>();
        var first = source.Select(CertificateUsage.Mx, null)!;
        var reload = Assert.Single(services.GetServices<IHostedService>());
        await reload.StartAsync(CancellationToken.None);
        authority.Write(folder, "mx.platform.test");
        for (var i = 0; i < 100 && source.Select(CertificateUsage.Mx, null)!.Generation == first.Generation; i++)
            await Task.Delay(100);
        Assert.NotEqual(first.Generation, source.Select(CertificateUsage.Mx, null)!.Generation);
        await reload.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("Certificates:Hosts:0:HostName", null)]
    [InlineData("Certificates:Hosts:0:HostName", "not a name")]
    [InlineData("Certificates:Hosts:0:Usages", "Smtp")]
    [InlineData("Certificates:Hosts:0:DefaultFor", "Imap")]
    [InlineData("Certificates:Hosts:0:CertificatePath", "relative.crt")]
    [InlineData("Certificates:Hosts:0:KeyPath", null)]
    [InlineData("Certificates:Hosts:0:Source", "Acme")]
    [InlineData("Certificates:ReloadSeconds", "0")]
    public void A_wrong_setting_stops_the_process(string key, string? value)
    {
        var (certificate, private_) = authority.Write(folder, "mx.platform.test");
        var settings = Enabled(certificate, private_);
        settings[key] = value;
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var services = Services(settings);
            services.GetRequiredService<ICertificateSource>();
        });
    }

    [Fact]
    public void Enabled_without_hosts_is_refused() =>
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var services = Services(new() { ["Certificates:Enabled"] = "true" });
            services.GetRequiredService<ICertificateSource>();
        });
}
