using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Filtering;

/// <summary>A header an rspamd of the operator asks for, such as the password of its controller.</summary>
public sealed record RspamdSecretHeader(string Name, string Value)
{
    public override string ToString() => "RspamdSecretHeader [redacted]";
}

/// <summary>rspamd over HTTP, POST /checkv2 (015, ADR 0280). It is told the message and the organization, nothing
/// about the connection or the envelope, so that no check of a submitting address judges our own users. Only the
/// action "reject" rejects. Unavailable means rspamd was never reached; whatever goes wrong afterwards leaves the
/// message unanswered.</summary>
public sealed class RspamdContentFilter : IContentFilter, IDisposable
{
    public const string MeterName = "Rystem.CommunicationServices.ContentFilter";
    /// <summary>Checks one process has in progress at once, in all and for one organization.</summary>
    public const int MaximumChecks = 8, MaximumChecksPerOrganization = 2;
    private const int MaximumAnswerBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan LongestConnect = TimeSpan.FromSeconds(2);
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Checks = Meter.CreateCounter<long>("rystem.email.content_filter.checks",
        "{message}");
    private readonly Uri endpoint;
    private readonly TimeSpan timeout;
    private readonly ILogger? logger;
    private readonly RspamdSecretHeader? secret;
    private readonly HttpClient client;
    private readonly SemaphoreSlim places = new(MaximumChecks);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> organizations = new();
    private long nextWarning;

    public RspamdContentFilter(Uri url, TimeSpan timeout, ILogger? logger = null, RspamdSecretHeader? secret = null)
    {
        endpoint = new Uri(url.AbsoluteUri.TrimEnd('/') + "/checkv2");
        this.timeout = timeout;
        this.logger = logger;
        this.secret = secret;
        client = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            // Replicas added behind one address get their share.
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            // Shorter than the wait for an answer, so that no connection is told apart from no answer.
            ConnectTimeout = TimeSpan.FromTicks(Math.Min(LongestConnect.Ticks, timeout.Ticks / 2))
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<ContentVerdict> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var own = organizations.GetOrAdd(organizationId, static _ => new(MaximumChecksPerOrganization));
        // The organization's place first: one that sends a burst waits behind itself and holds no other place.
        if (!await EnterAsync(own, deadline.Token, ct)) return Unanswered("too many checks of one organization");
        try
        {
            if (!await EnterAsync(places, deadline.Token, ct)) return Unanswered("too many checks in progress");
            try { return await AskAsync(organizationId, message, deadline.Token, ct); }
            finally { places.Release(); }
        }
        finally { own.Release(); }
    }

    private static async Task<bool> EnterAsync(SemaphoreSlim places, CancellationToken deadline, CancellationToken ct)
    {
        try { await places.WaitAsync(deadline); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        return true;
    }

    private async Task<ContentVerdict> AskAsync(Guid organizationId, ReadOnlyMemory<byte> message,
        CancellationToken deadline, CancellationToken ct)
    {
        if (!OutgoingMessageLimits.Allow(message)) return Counted(ContentVerdict.Reject);
        string failure;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = new ReadOnlyMemoryContent(message) };
            // A signed-in sender to rspamd, also to one an operator configured their own way.
            request.Headers.Add("User", organizationId.ToString("D"));
            if (secret is not null) request.Headers.TryAddWithoutValidation(secret.Name, secret.Value);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                await using var reply = await response.Content.ReadAsStreamAsync(deadline);
                if (await RejectsAsync(reply, deadline) is { } rejects)
                    return Counted(rejects ? ContentVerdict.Reject : ContentVerdict.Accept);
                failure = "no action in the answer";
            }
            else failure = "status " + (int)response.StatusCode;
        }
        // No connection: rspamd never had the message.
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError)
        {
            return Unreached(ex.HttpRequestError.ToString());
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
        {
            return Unreached("no connection in time");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            failure = ex is OperationCanceledException ? "no answer in time" : ex.GetType().Name;
        }
        return Unanswered(failure);
    }

    // The action of the reply, which rspamd writes before the symbols: the rest, which can be large, is not read.
    // Null when the reply has none.
    private static async Task<bool?> RejectsAsync(Stream reply, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var state = new JsonReaderState();
        int filled = 0, total = 0;
        var named = false;
        while (true)
        {
            var read = await reply.ReadAsync(buffer.AsMemory(filled), ct);
            filled += read;
            total += read;
            if (Scan(buffer.AsSpan(0, filled), read == 0, ref state, ref named, out var consumed, out var rejects))
                return rejects;
            if (read == 0 || total > MaximumAnswerBytes) return null;
            buffer.AsSpan(consumed, filled - consumed).CopyTo(buffer);
            filled -= consumed;
            // One value fills the buffer by itself.
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
        }
    }

    // False while more of the reply is needed.
    private static bool Scan(ReadOnlySpan<byte> data, bool final, ref JsonReaderState state, ref bool named,
        out int consumed, out bool? rejects)
    {
        var reader = new Utf8JsonReader(data, final, state);
        rejects = null;
        consumed = 0;
        while (reader.Read())
        {
            if (named)
            {
                if (reader.TokenType == JsonTokenType.String) rejects = reader.ValueTextEquals("reject"u8);
                return true;
            }
            if (reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.EndObject))
                return true;
            named = reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName &&
                reader.ValueTextEquals("action"u8);
        }
        consumed = (int)reader.BytesConsumed;
        state = reader.CurrentState;
        return false;
    }

    private ContentVerdict Unreached(string failure)
    {
        Warn(failure);
        return Counted(ContentVerdict.Unavailable);
    }

    private ContentVerdict Unanswered(string failure)
    {
        Warn(failure);
        return Counted(ContentVerdict.Unanswered);
    }

    private static ContentVerdict Counted(ContentVerdict verdict)
    {
        Checks.Add(1, new KeyValuePair<string, object?>("outcome", verdict switch
        {
            ContentVerdict.Accept => "accepted", ContentVerdict.Reject => "rejected",
            ContentVerdict.Unavailable => "unavailable", _ => "unanswered"
        }));
        return verdict;
    }

    // Once a minute: an outage does not write a line for every message.
    private void Warn(string failure)
    {
        var now = Environment.TickCount64;
        var due = Interlocked.Read(ref nextWarning);
        if (now < due || Interlocked.CompareExchange(ref nextWarning, now + 60_000, due) != due) return;
        logger?.LogWarning("The content filter at {Filter} did not judge a message: {Failure}.", endpoint.Authority, failure);
    }

    public void Dispose() => client.Dispose();
}

public static class ContentFilterConfiguration
{
    public const string Url = "ContentFilter:Rspamd:Url";
    private const string Timeout = "ContentFilter:Rspamd:TimeoutSeconds";
    private const string HeaderName = "ContentFilter:Rspamd:SecretHeader:Name";
    private const string HeaderValue = "ContentFilter:Rspamd:SecretHeader:Value";
    private const string Refuse = "ContentFilter:RefuseWhenUnavailable";

    /// <summary>Null when no filter is configured, which is the default.</summary>
    public static OutgoingContentCheck? Create(IConfiguration configuration, ILogger? logger)
    {
        var refuse = false;
        if (configuration[Refuse] is { Length: > 0 } choice && !bool.TryParse(choice, out refuse))
            throw new InvalidOperationException($"{Refuse} is true or false.");
        if (configuration[Url] is not { Length: > 0 } text) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidOperationException($"{Url} is an http or https address without user, query or fragment.");
        var seconds = 5;
        // API requests end at 20 seconds.
        if (configuration[Timeout] is { Length: > 0 } wait &&
            (!int.TryParse(wait, out seconds) || seconds is < 1 or > 15))
            throw new InvalidOperationException($"{Timeout} is between 1 and 15.");
        return new(new RspamdContentFilter(url, TimeSpan.FromSeconds(seconds), logger, Secret(configuration)),
            new MimeKitContentDraft(), refuse);
    }

    private static RspamdSecretHeader? Secret(IConfiguration configuration)
    {
        var (name, value) = (configuration[HeaderName] ?? "", configuration[HeaderValue] ?? "");
        if (name.Length == 0 && value.Length == 0) return null;
        using var probe = new HttpRequestMessage();
        // The value is a secret: no message repeats it.
        if (name.Length == 0 || value.Length == 0 ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)) ||
            new[] { "User", "Host", "Connection", "Expect", "Transfer-Encoding" }.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            !value.All(c => c is >= ' ' and <= '~') || !probe.Headers.TryAddWithoutValidation(name, value))
            throw new InvalidOperationException(
                $"{HeaderName} and {HeaderValue} are the name of a request header and its value: both or neither.");
        return new(name, value);
    }
}
