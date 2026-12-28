using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Rystem.CommunicationServices.Client;

/// <summary>One call to the service: the same request for every attempt.</summary>
internal sealed class ServiceCall<T>
{
    public required HttpMethod Method { get; init; }
    /// <summary>Relative to the base address.</summary>
    public required string Path { get; init; }
    public required string ApiKey { get; init; }
    public string? IdempotencyKey { get; init; }
    /// <summary>The content of one attempt.</summary>
    public Func<CancellationToken, ValueTask<HttpContent>>? Content { get; init; }
    public Action<HttpRequestHeaders>? Headers { get; init; }
    /// <summary>Why the content of the last attempt could not be read; nothing the network did.</summary>
    public Func<Exception?>? LocalFault { get; init; }
    public TimeSpan? Timeout { get; init; }
    /// <summary>The places the attempts of this kind of call share, across the client.</summary>
    public SemaphoreSlim? Places { get; init; }
    /// <summary>About how long to wait first for a place, after a 429 that gives no reason or says all are taken; the
    /// wait doubles with every attempt and is never shorter than what the answer asks.</summary>
    public TimeSpan BusyDelay { get; init; } = TimeSpan.FromSeconds(1);
    public required Func<HttpStatusCode, bool> Succeeded { get; init; }
    /// <summary>Reads a successful answer; the element is undefined for an empty one.</summary>
    public required Func<JsonElement, T> Read { get; init; }
}

/// <summary>A body that counts how often it was written: more than once means that another layer sent the request
/// again.</summary>
internal interface ICountedContent
{
    int Sends { get; }
}

/// <summary>The bytes of a message.</summary>
internal sealed class MessageContent : HttpContent, ICountedContent
{
    private readonly byte[] body;

    public MessageContent(byte[] body)
    {
        this.body = body;
        Headers.ContentType = new("application/json") { CharSet = "utf-8" };
    }

    public int Sends { get; private set; }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        Sends++;
        return stream.WriteAsync(body, cancellationToken).AsTask();
    }

    protected override bool TryComputeLength(out long length)
    {
        length = body.Length;
        return true;
    }
}

/// <summary>Whether something was sent that the service may have acted on.</summary>
internal sealed class Outcome
{
    public bool MayHaveBeenAccepted { get; set; }
}

internal sealed class ServiceTransport(HttpClient http, ClientSettings settings)
{
    private const int MaximumErrorBytes = 64 * 1024;
    // A page of 100 events of at most 8 KiB each.
    private const int MaximumAnswerBytes = 1024 * 1024;

    /// <summary>Repeats a call that failed temporarily: the same key and bytes, after the longer of the backoff and
    /// what the service asks, as long as the next attempt can start before the deadline.</summary>
    public async Task<T> ExecuteAsync<T>(ServiceCall<T> call, Outcome outcome, CancellationToken ct)
    {
        var started = settings.Time.GetTimestamp();
        var secondChanceUsed = false;
        for (var attempt = 1; ; attempt++)
        {
            if (call.Places is { } places)
            {
                // Waiting for a turn among the calls of this client is not time the service took.
                var queued = settings.Time.GetTimestamp();
                await places.WaitAsync(ct).ConfigureAwait(false);
                started += settings.Time.GetTimestamp() - queued;
            }
            var remaining = settings.OperationTimeout - settings.Time.GetElapsedTime(started);
            var timeout = call.Timeout ?? settings.RequestTimeout;
            try
            {
                try
                {
                    return await AttemptAsync(call, outcome, remaining < timeout ? remaining : timeout, ct).ConfigureAwait(false);
                }
                // Not held while waiting for the next attempt.
                finally { call.Places?.Release(); }
            }
            catch (RystemApiException error) when (error.Transient && attempt < settings.MaxAttempts)
            {
                if (error.RetryAfter > settings.MaxRetryAfter) throw;
                // Worth one more try only: a file too slow once may have met a passing stall, and a full quota may be
                // freed by the files other sends are about to use. When that is not so, it stays so for long.
                if (error.ErrorCode is RystemErrorCode.UploadTooSlow or RystemErrorCode.StorageCapacityExceeded)
                {
                    if (secondChanceUsed) throw;
                    secondChanceUsed = true;
                }
                var delay = Backoff(attempt) * (error.StatusCode == HttpStatusCode.TooManyRequests &&
                    error.ErrorCode is RystemErrorCode.None or RystemErrorCode.UploadConcurrencyLimit
                        ? call.BusyDelay.TotalSeconds : 1);
                if (error.RetryAfter is { } asked && asked > delay) delay = asked;
                if (settings.Time.GetElapsedTime(started) + delay >= settings.OperationTimeout) throw;
                await Task.Delay(delay, settings.Time, ct).ConfigureAwait(false);
            }
        }
    }

    // About 1, 2, 4 seconds, spread so that clients that failed together do not return together.
    private static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds((1 << (attempt - 1)) * (0.8 + Random.Shared.NextDouble() * 0.4));

    private async Task<T> AttemptAsync<T>(ServiceCall<T> call, Outcome outcome, TimeSpan limit, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(call.Method, new Uri(settings.BaseAddress, call.Path));
        request.Headers.Authorization = new("Bearer", call.ApiKey);
        if (call.IdempotencyKey is not null) request.Headers.Add("Idempotency-Key", call.IdempotencyKey);
        call.Headers?.Invoke(request.Headers);
        if (call.Content is not null) request.Content = await call.Content(ct).ConfigureAwait(false);
        var sent = request.RequestUri!;
        using var timeout = new CancellationTokenSource(limit > TimeSpan.Zero ? limit : TimeSpan.Zero, settings.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        ct.ThrowIfCancellationRequested();
        var before = outcome.MayHaveBeenAccepted;
        // Until an answer says otherwise, what left may have arrived.
        outcome.MayHaveBeenAccepted = true;
        // An earlier copy sent by another layer may have arrived, whatever answered the last one.
        bool SentAgain() => request.Content is ICountedContent { Sends: > 1 };
        HttpStatusCode? status = null;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
            status = response.StatusCode;
            // .NET drops the credential when it follows a redirect; a handler that only rewrites the address keeps it.
            if (response.RequestMessage is { Headers.Authorization: null } followed && followed.RequestUri != sent)
                throw Unreadable(call, outcome, status,
                    "The Rystem email client was redirected: the HttpClient it was given must not follow redirects.",
                    transient: false);
            var succeeded = call.Succeeded(response.StatusCode);
            if (!succeeded && call.LocalFault?.Invoke() is { } unread) ExceptionDispatchInfo.Throw(unread);
            var body = await ReadAsync(response.Content, succeeded ? MaximumAnswerBytes : MaximumErrorBytes, linked.Token)
                .ConfigureAwait(false);
            // A success nobody promised, such as the page of a portal, says nothing about what happened.
            if (!succeeded && response.IsSuccessStatusCode)
                throw Unreadable(call, outcome, status,
                    $"The Rystem email API answered {(int)response.StatusCode} with a response that cannot be read.");
            if (!succeeded)
            {
                var refusal = Refusal(call, response, body);
                outcome.MayHaveBeenAccepted = before || SentAgain() || MayHaveActed(refusal);
                throw Complete(refusal, call, outcome);
            }
            try
            {
                if (body is null) throw new JsonException("The answer is too large.");
                if (body.Length == 0) return call.Read(default);
                using var document = JsonDocument.Parse(body);
                return call.Read(document.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw Unreadable(call, outcome, status,
                    $"The Rystem email API answered {(int)response.StatusCode} with a response that cannot be read.");
            }
        }
        catch (Exception) when (call.LocalFault?.Invoke() is { } fault)
        {
            ExceptionDispatchInfo.Throw(fault);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // Nothing left when no connection could be made.
            if (!SentAgain() && ex is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                        or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError
                })
                outcome.MayHaveBeenAccepted = before;
            throw new RystemApiException(ex is OperationCanceledException
                ? "The Rystem email API did not answer in time."
                : "The Rystem email API could not be reached.", ex)
            {
                StatusCode = status, IdempotencyKey = call.IdempotencyKey,
                MayHaveBeenAccepted = call.IdempotencyKey is not null && outcome.MayHaveBeenAccepted, Transient = true
            };
        }
        // Whatever else a handler of the application throws. The request may have left.
        catch (Exception ex) when (ex is not RystemApiException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new RystemApiException("The request to the Rystem email API failed in the HTTP pipeline.", ex)
            {
                StatusCode = status, IdempotencyKey = call.IdempotencyKey,
                MayHaveBeenAccepted = call.IdempotencyKey is not null && outcome.MayHaveBeenAccepted
            };
        }
    }

    private static RystemApiException Unreadable<T>(ServiceCall<T> call, Outcome outcome, HttpStatusCode? status, string message,
        bool transient = true) => new(message)
        {
            StatusCode = status, IdempotencyKey = call.IdempotencyKey,
            MayHaveBeenAccepted = call.IdempotencyKey is not null && outcome.MayHaveBeenAccepted, Transient = transient
        };

    /// <summary>A refusal with one of these codes stored nothing; any other timeout or server failure may have.</summary>
    private static bool MayHaveActed(RystemApiException refusal) =>
        refusal.StatusCode is HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError &&
        refusal.ErrorCode is not (RystemErrorCode.ContentCheckUnavailable or RystemErrorCode.ScannerUnavailable
            or RystemErrorCode.ContentStorageUnavailable or RystemErrorCode.StorageCapacityExceeded
            or RystemErrorCode.UploadTooSlow);

    private static RystemApiException Complete<T>(RystemApiException refusal, ServiceCall<T> call, Outcome outcome) =>
        new(refusal.Message)
        {
            StatusCode = refusal.StatusCode, ErrorCode = refusal.ErrorCode, Code = refusal.Code, RetryAfter = refusal.RetryAfter,
            IdempotencyKey = call.IdempotencyKey,
            MayHaveBeenAccepted = call.IdempotencyKey is not null && outcome.MayHaveBeenAccepted,
            Variable = refusal.Variable, MaximumRecipients = refusal.MaximumRecipients, Window = refusal.Window,
            RawWindow = refusal.RawWindow,
            Transient = refusal.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout || refusal.ErrorCode == RystemErrorCode.UploadInProgress
        };

    private RystemApiException Refusal<T>(ServiceCall<T> call, HttpResponseMessage response, byte[]? body)
    {
        string? code = null, variable = null, window = null;
        int? maximum = null, seconds = null;
        if (body is { Length: > 0 })
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    code = Token(root, "code");
                    window = Token(root, "window");
                    if (root.TryGetProperty("variable", out var name) && name.ValueKind == JsonValueKind.String &&
                        name.GetString() is { Length: <= 1024 } path) variable = path;
                    maximum = Number(root, "maximum");
                    seconds = Number(root, "retryAfterSeconds");
                }
            }
            // A body of a proxy is not an error of its own.
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - settings.Time.GetUtcNow()
            : seconds is { } value ? TimeSpan.FromSeconds(value) : (TimeSpan?)null);
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        var number = (int)response.StatusCode;
        return new($"The Rystem email API refused the request: {number}{(code is null ? "" : " " + code)}.")
        {
            StatusCode = response.StatusCode, Code = code, ErrorCode = ResponseJson.ErrorCode(code), RetryAfter = wait,
            Variable = variable, MaximumRecipients = maximum,
            Window = window is null ? null : ResponseJson.Window(window), RawWindow = window
        };
    }

    // Codes are short lower-case words; anything else is not one of this service and is not repeated.
    private static string? Token(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: >= 1 and <= 64 } text && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
            ? text : null;

    private static int? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) &&
        number >= 0 ? number : null;

    /// <returns>Null when the body is longer than the bound.</returns>
    private static async Task<byte[]?> ReadAsync(HttpContent content, int maximum, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maximum) return null;
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maximum) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
