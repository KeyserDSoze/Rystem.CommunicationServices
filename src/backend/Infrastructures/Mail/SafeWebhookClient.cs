using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <param name="AllowPrivate">Lab only: private and loopback destinations may be reached.</param>
/// <param name="AllowAnyPort">Lab only: other ports than 443 and 8443.</param>
public sealed record WebhookDestinationOptions(bool AllowPrivate = false, bool AllowAnyPort = false)
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    public RefusedDestinations? Refused { get; init; }
    /// <summary>Tests only: an authority of their own. The name of the certificate is checked in any case.</summary>
    internal X509ChainPolicy? TrustPolicy { get; init; }
}

/// <summary>Sends one signed request to a customer's URL (003-FR-018): the name is resolved, every address must be
/// public and none of the installation's own, the connection goes to a checked address with the usual certificate and
/// name validation, and nothing is followed, stored or sent through a proxy. Each attempt has a connection of its
/// own.</summary>
public sealed class SafeWebhookClient(IHostResolver resolver, WebhookDestinationOptions options) : IWebhookSender
{
    private const int MaximumResponseBytes = 4096;

    internal static SocketsHttpHandler CreateHandler(IHostResolver resolver, WebhookDestinationOptions options)
    {
        var connector = new SafeSocketConnector(resolver);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, PooledConnectionLifetime = TimeSpan.Zero,
            AutomaticDecompression = DecompressionMethods.None, ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 16, MaxResponseDrainSize = 0,
            // The addresses are checked and then connected to, so a name cannot change in between.
            ConnectCallback = async (context, ct) => new NetworkStream(await connector.ConnectAsync(
                context.DnsEndPoint.Host, context.DnsEndPoint.Port, options.AllowPrivate, ct, options.Refused), ownsSocket: true)
        };
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        if (options.TrustPolicy is { } trust) handler.SslOptions.CertificateChainPolicy = trust;
        return handler;
    }

    public async Task<WebhookSendResult> SendAsync(WebhookRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        WebhookSendResult Failed(WebhookFailure failure) => new(null, failure, null, Stopwatch.GetElapsedTime(started));
        if (WebhookUrlRules.Parse(request.Url, options.AllowAnyPort, options.AllowPrivate) is not { } url ||
            options.Refused?.Name(url.IdnHost) == true) return Failed(WebhookFailure.Url);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.Timeout);
        try
        {
            using var client = new HttpClient(CreateHandler(resolver, options), disposeHandler: true)
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(request.Body) };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            message.Headers.TryAddWithoutValidation("user-agent", "Rystem-Webhooks/1");
            message.Headers.Add("webhook-id", request.Id);
            message.Headers.Add("webhook-timestamp", request.Timestamp.ToString(CultureInfo.InvariantCulture));
            message.Headers.TryAddWithoutValidation("webhook-signature", request.Signature);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            // Three digits under 100 are read as a status, but are none.
            if ((int)response.StatusCode < 100) return Failed(WebhookFailure.Response);
            var result = new WebhookSendResult((int)response.StatusCode,
                response.IsSuccessStatusCode ? null : WebhookFailure.Status, RetryAfter(response), Stopwatch.GetElapsedTime(started));
            await DiscardAsync(response, deadline.Token);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Failed(WebhookFailure.Timeout); }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested) { return Failed(Classify(ex)); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException)
        {
            return Failed(WebhookFailure.Response);
        }
    }

    // Read so that a small answer ends cleanly; anything longer goes with the connection.
    private static async Task DiscardAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaximumResponseBytes];
            int total = 0, read;
            while (total < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(total), ct)) > 0) total += read;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if ((int)response.StatusCode is not (429 or 503) || response.Headers.RetryAfter is not { } value) return null;
        var wait = value.Delta ?? value.Date - DateTimeOffset.UtcNow;
        return wait > TimeSpan.Zero ? wait : null;
    }

    private static WebhookFailure Classify(HttpRequestException exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is DestinationException destination)
                return destination.Failure switch
                {
                    DestinationFailure.Dns => WebhookFailure.Dns, DestinationFailure.Address => WebhookFailure.Address,
                    DestinationFailure.Refused => WebhookFailure.Url,
                    _ => WebhookFailure.Connect
                };
            if (inner is AuthenticationException) return WebhookFailure.Tls;
        }
        return exception.HttpRequestError switch
        {
            HttpRequestError.SecureConnectionError => WebhookFailure.Tls,
            HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError => WebhookFailure.Connect,
            _ => WebhookFailure.Response
        };
    }
}
