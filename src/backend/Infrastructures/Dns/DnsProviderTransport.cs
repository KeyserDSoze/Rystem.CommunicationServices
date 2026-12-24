namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>The one connection pool towards DNS providers: no redirects, no cookies, a bounded answer.</summary>
public static class DnsProviderTransport
{
    public const int MaximumResponseBytes = 1024 * 1024;

    public static HttpMessageHandler Shared { get; } = new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
}

/// <summary>How the providers other than Azure are reached; only tests register another handler.</summary>
public sealed record DnsProviderHttp(HttpMessageHandler Handler);

internal sealed class BoundedResponses : DelegatingHandler
{
    private readonly HttpMessageInvoker inner;
    public BoundedResponses(HttpMessageHandler transport) => inner = new(transport, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await inner.SendAsync(request, ct);
        try
        {
            if ((int)response.StatusCode is >= 300 and < 400) throw new HttpRequestException("Redirects are not followed.");
            await response.Content.LoadIntoBufferAsync(DnsProviderTransport.MaximumResponseBytes, ct);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
