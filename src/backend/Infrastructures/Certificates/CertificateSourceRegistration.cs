using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Certificates;

/// <summary>Certificates:* (006). Off by default; only operator files are released.</summary>
public static class CertificateSourceRegistration
{
    public static IServiceCollection AddCertificateSource(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Certificates:Enabled"))
            return services.AddSingleton<ICertificateSource>(new NoCertificates());
        var seconds = configuration.GetValue("Certificates:ReloadSeconds", 60);
        if (seconds is < 1 or > 3600)
            throw new InvalidOperationException("Certificates:ReloadSeconds is between 1 and 3600.");
        var hosts = configuration.GetSection("Certificates:Hosts").GetChildren().Select(Host).ToArray();
        if (hosts.Length == 0) throw new InvalidOperationException("Certificates:Enabled needs Certificates:Hosts.");
        if (hosts.Select(x => x.HostName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != hosts.Length ||
            Enum.GetValues<CertificateUsage>().Any(usage => hosts.Count(x => x.DefaultFor.Contains(usage)) > 1))
            throw new InvalidOperationException("Certificates:Hosts lists each name once, with one default per usage.");
        services.AddSingleton(_ => new FileCertificateSource(hosts, TimeProvider.System));
        services.AddSingleton<ICertificateSource>(x => x.GetRequiredService<FileCertificateSource>());
        services.AddSingleton<IHostedService>(x => new Reload(x.GetRequiredService<FileCertificateSource>(),
            TimeSpan.FromSeconds(seconds), x.GetService<ILogger<FileCertificateSource>>()));
        return services;
    }

    private static CertificateHost Host(IConfigurationSection section)
    {
        var name = section["HostName"];
        if (name is null || HostName.Normalize(name) is not { } host)
            throw new InvalidOperationException("Certificates:Hosts needs a HostName.");
        if (section["Source"] is { Length: > 0 } source && !source.Equals("File", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the File certificate source is released.");
        var usages = Usages(section, "Usages");
        var defaults = Usages(section, "DefaultFor");
        if (usages.Count == 0 || defaults.Except(usages).Any())
            throw new InvalidOperationException("Certificates:Hosts needs Usages, and DefaultFor only among them.");
        return new(host, usages, defaults, AbsolutePath(section, "CertificatePath")!, AbsolutePath(section, "KeyPath")!,
            AbsolutePath(section, "KeyPasswordPath", optional: true));
    }

    // "Mx,Submission" or a list.
    private static IReadOnlyList<CertificateUsage> Usages(IConfigurationSection section, string key)
    {
        var child = section.GetSection(key);
        var values = child.Value is { } text ? [text] : child.GetChildren().Select(x => x.Value ?? "");
        return values.SelectMany(x => x.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(x => Enum.TryParse<CertificateUsage>(x, true, out var usage) && Enum.IsDefined(usage) && !int.TryParse(x, out _)
                ? usage : throw new InvalidOperationException("Certificate usages are Web, Mx, Submission or Imap."))
            .Distinct().ToArray();
    }

    private static string? AbsolutePath(IConfigurationSection section, string key, bool optional = false)
    {
        var value = section[key];
        if (string.IsNullOrEmpty(value) && optional) return null;
        return !string.IsNullOrEmpty(value) && Path.IsPathFullyQualified(value)
            ? value : throw new InvalidOperationException($"Certificates:Hosts needs an absolute {key}.");
    }

    private sealed class NoCertificates : ICertificateSource
    {
        public ServerCertificate? Select(CertificateUsage usage, string? serverName) => null;
    }

    private sealed class Reload(FileCertificateSource source, TimeSpan interval, ILogger? logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var reported = "";
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    source.Refresh();
                    // Once per change. Host names are the operator's own settings.
                    var errors = string.Join(", ", source.States.Where(x => x.Error is not null).Select(x => x.HostName + ": " + x.Error));
                    if (errors != reported && errors.Length > 0)
                        logger?.LogError("Certificate files refused, the last good certificate stays: {Errors}", errors);
                    reported = errors;
                }
            }
            catch (OperationCanceledException) { }
        }
    }
}
