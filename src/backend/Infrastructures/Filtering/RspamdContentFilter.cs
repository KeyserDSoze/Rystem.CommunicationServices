using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Filtering;

/// <summary>rspamd over HTTP, POST /checkv2 (015, ADR 0280). It is told the message and the organization, nothing
/// about the connection or the envelope, so that no check of a submitting address judges our own users. Only the
/// action "reject" rejects; whatever is not an answer is unavailable.</summary>
public sealed class RspamdContentFilter : IContentFilter, IDisposable
{
    public const string MeterName = "Rystem.CommunicationServices.ContentFilter";
    private const int MaximumAnswerBytes = 1024 * 1024;
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Checks = Meter.CreateCounter<long>("rystem.email.content_filter.checks",
        "{message}");
    private readonly Uri endpoint;
    private readonly TimeSpan timeout;
    private readonly ILogger? logger;
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        // Replicas added behind one address get their share.
        PooledConnectionLifetime = TimeSpan.FromMinutes(1)
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaximumAnswerBytes };
    private long nextWarning;

    public RspamdContentFilter(Uri url, TimeSpan timeout, ILogger? logger = null)
    {
        endpoint = new Uri(url.AbsoluteUri.TrimEnd('/') + "/checkv2");
        this.timeout = timeout;
        this.logger = logger;
    }

    public async Task<ContentVerdict> CheckAsync(Guid organizationId, ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        string failure;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = new ReadOnlyMemoryContent(message) };
            // A signed-in sender to rspamd, also to one an operator configured their own way.
            request.Headers.Add("User", organizationId.ToString("D"));
            using var response = await client.SendAsync(request, deadline.Token);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var answer = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
                if (answer.RootElement is { ValueKind: JsonValueKind.Object } root &&
                    root.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String)
                    return Counted(action.ValueEquals("reject") ? ContentVerdict.Reject : ContentVerdict.Accept);
                failure = "no action in the answer";
            }
            else failure = "status " + (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            failure = ex is OperationCanceledException ? "no answer in time" : ex.GetType().Name;
        }
        Warn(failure);
        return Counted(ContentVerdict.Unavailable);
    }

    private static ContentVerdict Counted(ContentVerdict verdict)
    {
        Checks.Add(1, new KeyValuePair<string, object?>("outcome", verdict switch
        {
            ContentVerdict.Accept => "accepted", ContentVerdict.Reject => "rejected", _ => "unavailable"
        }));
        return verdict;
    }

    // Once a minute: an outage does not write a line for every message.
    private void Warn(string failure)
    {
        var now = Environment.TickCount64;
        var due = Interlocked.Read(ref nextWarning);
        if (now < due || Interlocked.CompareExchange(ref nextWarning, now + 60_000, due) != due) return;
        logger?.LogWarning("The content filter at {Filter} did not answer: {Failure}.", endpoint.Authority, failure);
    }

    public void Dispose() => client.Dispose();
}

public static class ContentFilterConfiguration
{
    public const string Url = "ContentFilter:Rspamd:Url";
    private const string Timeout = "ContentFilter:Rspamd:TimeoutSeconds";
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
        if (configuration[Timeout] is { Length: > 0 } wait &&
            (!int.TryParse(wait, out seconds) || seconds is < 1 or > 30))
            throw new InvalidOperationException($"{Timeout} is between 1 and 30.");
        return new(new RspamdContentFilter(url, TimeSpan.FromSeconds(seconds), logger), new MimeKitContentDraft(), refuse);
    }
}
