using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Explicit metrics-only export. No trace, log or HTTP/database instrumentation.</summary>
public sealed class AggregateMetricsExporter(IConfiguration configuration) : IHostedService,IDisposable
{
    private MeterProvider? provider;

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
        try
        {
            provider=Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(ResourceBuilder.CreateEmpty().AddAttributes(new Dictionary<string,object>
                {
                    ["service.name"]="Rystem.CommunicationServices",
                    ["service.instance.id"]=Guid.NewGuid().ToString("N")
                }))
                .AddMeter(PublicEmailRequestBudget.MeterName,WorkerTelemetry.MeterName)
                .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
                .AddOtlpExporter((options,reader)=>
                {
                    options.Endpoint=endpoint;
                    options.Protocol=OtlpExportProtocol.HttpProtobuf;
                    options.Headers="";
                    options.TimeoutMilliseconds=5000;
                    options.HttpClientFactory=()=>new HttpClient(new SocketsHttpHandler
                    {
                        AllowAutoRedirect=false,UseProxy=false,UseCookies=false
                    }){Timeout=TimeSpan.FromSeconds(5)};
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds=60000;
                    reader.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds=5000;
                }).Build();
        }
        catch(Exception)
        {
            throw new InvalidOperationException("Aggregate metrics exporter configuration refused.");
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()=>Interlocked.Exchange(ref provider,null)?.Dispose();
}
