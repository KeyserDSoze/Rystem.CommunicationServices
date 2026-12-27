using System.Security.Cryptography.X509Certificates;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Rystem.CommunicationServices.Infrastructures.Filtering;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Explicit metrics-only export. No trace, log or HTTP/database instrumentation.</summary>
public sealed class AggregateMetricsExporter(IConfiguration configuration) : IHostedService,IDisposable
{
    private MeterProvider? provider;
    private X509Certificate2? trustRoot;
    private X509Certificate2? publisherCertificate;

    public static Uri? Endpoint(IConfiguration configuration)
    {
        if(!configuration.GetValue<bool>("Telemetry:MetricsEnabled")) return null;
        var endpoint=configuration["Telemetry:MetricsEndpoint"];
        if(endpoint is not {Length:>=1 and <=512} ||
            !Uri.TryCreate(endpoint,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps ||
            uri.HostNameType==UriHostNameType.Unknown || string.IsNullOrEmpty(uri.Host) ||
            uri.AbsolutePath!="/v1/metrics" || uri.UserInfo.Length!=0 || uri.Query.Length!=0 ||
            uri.Fragment.Length!=0 || endpoint.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Explicit private HTTPS metrics endpoint required.");
        return uri;
    }

    public static string ProfileLabel(IConfiguration configuration)=>configuration["HostRuntime:Profile"] switch
    {
        null or "Combined"=>"combined",
        "Administration"=>"administration",
        "EmailApi"=>"email_api",
        "Dispatch"=>"dispatch",
        "DnsRefresh"=>"dns_refresh",
        "Retention"=>"retention",
        "Webhooks"=>"webhooks",
        _=>throw new InvalidOperationException("Unsupported metrics runtime profile.")
    };

    public static string[] MeterNames(string profile)=>profile switch
    {
        "combined"=>[PublicEmailRequestBudget.MeterName,WorkerTelemetry.MeterName,RspamdContentFilter.MeterName],
        "email_api"=>[PublicEmailRequestBudget.MeterName,RspamdContentFilter.MeterName],
        "dispatch" or "dns_refresh" or "retention" or "webhooks"=>[WorkerTelemetry.MeterName],
        _=>throw new InvalidOperationException("No email metrics for this runtime profile.")
    };

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint=Endpoint(configuration);
        if(endpoint is null) return Task.CompletedTask;
        // Reject ambient OTEL_* overrides (headers, resource labels, exporters,
        // retries, disk persistence or instrumentation). Use only explicit configuration.
        if(Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Any(name=>name.StartsWith("OTEL_",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Ambient telemetry overrides are not supported.");
        var profile=ProfileLabel(configuration);
        var meters=MeterNames(profile);
        try
        {
            trustRoot=MetricsCollectorTrust.Load(configuration);
            publisherCertificate=MetricsPublisherCertificate.Load(configuration,trustRoot);
            provider=Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddAttributes(new Dictionary<string,object>
                {
                    ["service.name"]="Rystem.CommunicationServices",
                    ["rystem.runtime.profile"]=profile,
                    ["service.instance.id"]=Guid.NewGuid().ToString("N")
                }))
                .AddMeter(meters)
                .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
                .AddOtlpExporter((options,reader)=>
                {
                    options.Endpoint=endpoint;
                    options.Protocol=OtlpExportProtocol.HttpProtobuf;
                    options.Headers="";
                    options.TimeoutMilliseconds=5000;
                    options.HttpClientFactory=()=>
                    {
                        var handler=new SocketsHttpHandler
                        {
                            AllowAutoRedirect=false,UseProxy=false,UseCookies=false
                        };
                        if(trustRoot is not null)
                        {
                            handler.SslOptions=MetricsCollectorTrust.Options(trustRoot);
                            if(publisherCertificate is not null)
                                handler.SslOptions.ClientCertificates=new X509CertificateCollection { publisherCertificate };
                        }
                        return new HttpClient(handler){Timeout=TimeSpan.FromSeconds(5)};
                    };
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds=60000;
                    reader.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds=5000;
                }).Build();
        }
        catch(Exception)
        {
            Dispose();
            throw new InvalidOperationException("Aggregate metrics exporter configuration refused.");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        try { Interlocked.Exchange(ref provider,null)?.Dispose(); }
        finally
        {
            try { Interlocked.Exchange(ref publisherCertificate,null)?.Dispose(); }
            finally { Interlocked.Exchange(ref trustRoot,null)?.Dispose(); }
        }
    }
}
