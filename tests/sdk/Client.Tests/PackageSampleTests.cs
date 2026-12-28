using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Runs only with the program tools/sdk/check-package.sh built from the README and the packed library.</summary>
public sealed class PackageSampleFactAttribute : FactAttribute
{
    public PackageSampleFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SDK_SAMPLE")))
            Skip = "Run by tools/sdk/check-package.sh.";
    }
}

[Collection(HostCollection.Name)]
public sealed class PackageSampleTests
{
    [PackageSampleFact]
    public async Task The_sample_of_the_README_runs_against_the_service_with_the_installed_package()
    {
        await using var lab = await ServiceLab.CreateAsync();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var trusted = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(trusted, certificate.ExportCertificatePem());
            var host = lab.Start();
            host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            host.StartServer();
            var port = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
                .Addresses.Single()).Port;

            var program = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { Environment.GetEnvironmentVariable("SDK_SAMPLE")! },
                Environment =
                {
                    ["RYSTEM_URL"] = $"https://localhost:{port}/", ["RYSTEM_API_KEY"] = lab.ApiKey,
                    ["RYSTEM_SENDER_ID"] = lab.SenderId.ToString(), ["RYSTEM_FROM"] = ServiceLab.From,
                    // The certificate of this test is trusted by the sample process only.
                    ["SSL_CERT_FILE"] = trusted
                }
            };
            using var process = Process.Start(program)!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            Assert.True(process.ExitCode == 0, await errors);
            var line = (await output).Trim();
            var id = await lab.ScalarAsync<Guid>("SELECT id FROM email_outbox");
            Assert.Equal($"{id} Pending", line);
            if (Environment.GetEnvironmentVariable("SDK_SAMPLE_OUTPUT") is { } report)
                await File.WriteAllTextAsync(report, line);
        }
        finally { File.Delete(trusted); }
    }
}
