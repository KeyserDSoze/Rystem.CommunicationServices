using System.Net;

namespace Rystem.CommunicationServices.Client;

/// <summary>Client of the public email API. Thread safe: keep one for the application.</summary>
public sealed class RystemEmailClient : IRystemEmailClient, IDisposable
{
    /// <summary>The name of the <see cref="HttpClient"/> registered by <c>AddRystemEmailClient</c>.</summary>
    public const string HttpClientName = "Rystem.CommunicationServices.Client";

    private const string Messages = "api/email/messages";
    private readonly ClientSettings settings;
    private readonly ServiceTransport transport;
    private readonly HttpClient? owned;

    /// <summary>A client with a connection of its own, which follows no redirect.</summary>
    public RystemEmailClient(RystemClientOptions options)
    {
        settings = ClientSettings.From(options);
        owned = new HttpClient(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        transport = new(owned, settings);
    }

    /// <summary>A client over an <see cref="HttpClient"/> of the caller, which keeps it. Its handler must not follow
    /// redirects, and its timeout also applies.</summary>
    public RystemEmailClient(HttpClient httpClient, RystemClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        settings = ClientSettings.From(options);
        transport = new(httpClient, settings);
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    /// <inheritdoc/>
    public async Task<SendReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var idempotencyKey = message.IdempotencyKey is { } chosen ? IdempotencyKey.Require(chosen) : IdempotencyKey.New();
        var body = RequestJson.Message(message);
        var outcome = new Outcome();
        try
        {
            var apiKey = await settings.KeyAsync(cancellationToken).ConfigureAwait(false);
            return await transport.ExecuteAsync(new ServiceCall<SendReceipt>
            {
                Method = HttpMethod.Post, Path = Messages, ApiKey = apiKey, IdempotencyKey = idempotencyKey,
                Content = () => Json(body), Succeeded = status => status == HttpStatusCode.Accepted,
                Read = root => ResponseJson.Receipt(root, idempotencyKey)
            }, outcome, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new RystemOperationCanceledException(cancellationToken)
            {
                IdempotencyKey = idempotencyKey, MayHaveBeenAccepted = outcome.MayHaveBeenAccepted
            };
        }
    }

    /// <inheritdoc/>
    public Task<MessageStatus> GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        ReadAsync($"{Messages}/{messageId:D}", ResponseJson.Status, cancellationToken);

    /// <inheritdoc/>
    public Task<EmailEventPage> GetEventsAsync(Guid messageId, int after = 0, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        return ReadAsync(FormattableString.Invariant($"{Messages}/{messageId:D}/events?after={after}&limit={limit}"),
            ResponseJson.Events, cancellationToken);
    }

    private async Task<T> ReadAsync<T>(string path, Func<System.Text.Json.JsonElement, T> read, CancellationToken ct)
    {
        var apiKey = await settings.KeyAsync(ct).ConfigureAwait(false);
        return await transport.ExecuteAsync(new ServiceCall<T>
        {
            Method = HttpMethod.Get, Path = path, ApiKey = apiKey, Succeeded = status => status == HttpStatusCode.OK, Read = read
        }, new Outcome(), ct).ConfigureAwait(false);
    }

    private static ByteArrayContent Json(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        return content;
    }

    /// <summary>Releases the connections of a client that created them.</summary>
    public void Dispose() => owned?.Dispose();
}
