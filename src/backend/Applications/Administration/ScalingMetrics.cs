using System.Globalization;
using System.Text;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Figures an autoscaler reads, in the Prometheus text format (007). Counts only, with no organization,
/// address or any other tenant data, so no credential is asked for; off unless configured.</summary>
public static class ScalingMetrics
{
    public const string Setting = "Scaling:MetricsEnabled";
    public const string Path = "/metrics/scaling";

    public static void MapScalingMetrics(this IEndpointRouteBuilder endpoints,
        Func<CancellationToken, Task<(string Name, long Value)[]>> read) =>
        endpoints.MapGet(Path, async (HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            (string Name, long Value)[] figures;
            try { figures = await read(ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // No figure is better than a wrong one: the autoscaler keeps what it has.
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            var text = new StringBuilder();
            foreach (var (name, value) in figures)
                text.Append(CultureInfo.InvariantCulture, $"# TYPE {name} gauge\n{name} {value}\n");
            return Results.Text(text.ToString(), "text/plain; version=0.0.4", Encoding.UTF8);
        }).AllowAnonymous();

    public static Func<CancellationToken, Task<(string Name, long Value)[]>> Together(
        IReadOnlyList<Func<CancellationToken, Task<(string Name, long Value)[]>>> readers) => async ct =>
    {
        var figures = new List<(string Name, long Value)>(readers.Count);
        foreach (var read in readers) figures.AddRange(await read(ct));
        return [.. figures];
    };

    /// <summary>A figure that is read from the database at most every five seconds, whoever asks.</summary>
    public static Func<CancellationToken, Task<(string Name, long Value)[]>> Cached(string name,
        Func<CancellationToken, Task<long>> read)
    {
        var gate = new SemaphoreSlim(1);
        var fresh = TimeSpan.FromSeconds(5);
        long value = 0, at = 0;
        return async ct =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (at == 0 || TimeProvider.System.GetElapsedTime(at) >= fresh)
                {
                    value = await read(ct);
                    at = TimeProvider.System.GetTimestamp();
                }
                return [(name, value)];
            }
            finally { gate.Release(); }
        };
    }
}
