using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Infrastructures.Filtering;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class AggregateMetricsExporterTests
{
    private static IConfiguration Settings(bool enabled,string? endpoint)=>new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Telemetry:MetricsEnabled"]=enabled?"true":"false",
            ["Telemetry:MetricsEndpoint"]=endpoint
        }).Build();

    [Fact]
    public async Task Disabled_never_resolves_endpoint_or_starts_exporter()
    {
        var settings=Settings(false,"invalid private detail");
        Assert.Null(AggregateMetricsExporter.Endpoint(settings));
        using var exporter=new AggregateMetricsExporter(settings);
        await exporter.StartAsync(CancellationToken.None);
        await exporter.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://collector.example.test/v1/metrics")]
    [InlineData("https://collector.example.test")]
    [InlineData("https://collector.example.test/v1/traces")]
    [InlineData("https://user:secret@collector.example.test/v1/metrics")]
    [InlineData("https://collector.example.test/v1/metrics?token=secret")]
    [InlineData("https://collector.example.test/v1/metrics#secret")]
    public void Unsafe_endpoint_rejected_without_detail(string? endpoint)
    {
        var error=Assert.Throws<InvalidOperationException>(()=>AggregateMetricsExporter.Endpoint(Settings(true,endpoint)));
        Assert.DoesNotContain("secret",error.Message,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("EmailApi","email_api",PublicEmailRequestBudget.MeterName,RspamdContentFilter.MeterName)]
    [InlineData("Dispatch","dispatch",WorkerTelemetry.MeterName)]
    [InlineData("DnsRefresh","dns_refresh",WorkerTelemetry.MeterName)]
    [InlineData("Retention","retention",WorkerTelemetry.MeterName)]
    [InlineData("Webhooks","webhooks",WorkerTelemetry.MeterName)]
    public void Isolated_profile_exports_only_its_meters(string profile,string label,params string[] meters)
    {
        var config=Settings(true,"https://collector.internal:4318/v1/metrics");
        config["HostRuntime:Profile"]=profile;
        Assert.Equal(label,AggregateMetricsExporter.ProfileLabel(config));
        Assert.Equal(meters,AggregateMetricsExporter.MeterNames(label));
    }

    [Fact]
    public void Administrative_profile_has_no_email_export()
    {
        var config=Settings(true,"https://collector.internal:4318/v1/metrics");
        config["HostRuntime:Profile"]="Administration";
        Assert.Throws<InvalidOperationException>(()=>AggregateMetricsExporter.MeterNames(AggregateMetricsExporter.ProfileLabel(config)));
        config["HostRuntime:Profile"]="tenant-specific-label";
        Assert.Throws<InvalidOperationException>(()=>AggregateMetricsExporter.ProfileLabel(config));
    }

    [Fact]
    public void Explicit_https_metrics_endpoint_only()
    {
        Assert.Equal(new Uri("https://collector.example.test:4318/v1/metrics"),
            AggregateMetricsExporter.Endpoint(Settings(true,"https://collector.example.test:4318/v1/metrics")));
    }
}
