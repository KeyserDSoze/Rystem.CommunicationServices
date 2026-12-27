using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Rystem.CommunicationServices.Business.Marketplace;

namespace Rystem.CommunicationServices.Infrastructures.Marketplace;

/// <summary>Confirm, status, consumption and reconciliation of the hub, with the IP API key. Answers and errors are bounded; only a
/// short error code is ever kept.</summary>
public sealed class LicensingHubClient : ILicensingHubClient, IDisposable
{
    private const string Unreadable = "invalid_response";
    private const int MaximumResponseBytes = 256 * 1024;
    private readonly HttpClient http;
    private readonly string root;

    public LicensingHubClient(Uri url, string apiKey, HttpMessageHandler? handler = null)
    {
        http = new(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaximumResponseBytes };
        http.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        root = url.AbsoluteUri.TrimEnd('/') + "/api/public/marketplace/";
    }

    public async Task<ConfirmAnswer> ConfirmAsync(string subscriptionId, CancellationToken ct)
    {
        var (status, body) = await SendAsync(new(HttpMethod.Post,
            root + "licenses/" + Uri.EscapeDataString(subscriptionId) + "/confirm"), ct);
        using var document = body;
        // Only the hub's own words count: a wrong address or a maintenance page also answer 200.
        if (status == HttpStatusCode.OK)
            return Object(body) is { } answer && Text(answer, "status") == "active" ? new(true) : new(false, Unreadable);
        if (status == HttpStatusCode.Accepted) return new(false, "awaiting_hub");
        var code = Code(status, body);
        return new(false, code, KeyLimited(status, code));
    }

    public async Task<StatusAnswer> StatusAsync(string subscriptionId, CancellationToken ct)
    {
        var (status, body) = await SendAsync(new(HttpMethod.Get,
            root + "licenses/status?subscriptionId=" + Uri.EscapeDataString(subscriptionId)), ct);
        using var document = body;
        if (status != HttpStatusCode.OK)
        {
            var code = Code(status, body);
            return new(null, code, KeyLimited(status, code));
        }
        if (Object(body) is not { } answer || Text(answer, "marketplaceStatus") is null) return new(null, Unreadable);
        var term = answer.TryGetProperty("term", out var t) && t.ValueKind == JsonValueKind.Object ? t : (JsonElement?)null;
        return new(new(Text(answer, "marketplaceStatus"), Text(answer, "licenseStatus"), Text(answer, "planId"),
            term is { } start ? Time(start, "startDate") : null, term is { } end ? Time(end, "endDate") : null,
            Allowances(answer), Fee(answer)));
    }

    public async Task<ReportAnswer> ReportAsync(UsageBatch batch, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, root + "usage/consumption")
        {
            // Rebuilt from the stored batch: a retry is the same request.
            Content = JsonContent.Create(new
            {
                subscriptionId = batch.SubscriptionId, tagCode = batch.TagCode, quantity = batch.Quantity,
                occurredAt = batch.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            })
        };
        request.Headers.Add("Idempotency-Key", batch.Id.ToString("D"));
        var (status, body) = await SendAsync(request, ct);
        using var document = body;
        if (status is HttpStatusCode.Accepted or HttpStatusCode.OK)
            return Object(body) is { } answer && answer.TryGetProperty("accepted", out var accepted) &&
                accepted.ValueKind == JsonValueKind.True
                    ? new(ReportOutcome.Reported, Rating: new(Amount(answer, "ratedPau"), Amount(answer, "includedQuantity"),
                        Amount(answer, "billableQuantity"), Amount(answer, "remainingIncludedQuantity")))
                    : new(ReportOutcome.Failed, Unreadable);
        var code = Code(status, body);
        if (status != HttpStatusCode.Conflict && code is "subscription_not_active" or "idempotency_conflict")
            code = "http_" + ((int?)status ?? 0).ToString(CultureInfo.InvariantCulture);
        return new(KeyLimited(status, code) ? ReportOutcome.Throttled
            : status == HttpStatusCode.Conflict && code == "subscription_not_active" ? ReportOutcome.Inactive
            : ReportOutcome.Failed, code);
    }

    public async Task<UsageReadAnswer> UsageAsync(string subscriptionId, CancellationToken ct)
    {
        var (status, body) = await SendAsync(new(HttpMethod.Get,
            root + "usage/reconciliation?subscriptionId=" + Uri.EscapeDataString(subscriptionId)), ct);
        using var document = body;
        if (status != HttpStatusCode.OK)
        {
            var code = Code(status, body);
            return new(null, code, KeyLimited(status, code));
        }
        if (Object(body) is not { } answer || Text(answer, "subscriptionId") != subscriptionId ||
            !answer.TryGetProperty("days", out var days) || days.ValueKind != JsonValueKind.Array)
            return new(null, Unreadable);
        // The hub answers false for every subscription that is not active: only then does it mean test or trial.
        bool? billed = Text(answer, "marketplaceStatus") is null or "Subscribed" &&
            answer.TryGetProperty("billed", out var b) && b.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? b.GetBoolean() : null;
        return new(new(billed, Objects(days).Where(x => Day(x) is not null).Take(100)
            .Select(x => new HubUsageDay(Day(x)!, Tags(x), Metering(x))).ToList(), Time(answer, "endedAt")));
    }

    private static IEnumerable<JsonElement> Objects(JsonElement list) =>
        list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object);

    private static string? Day(JsonElement day) =>
        Text(day, "date") is { } text && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _) ? text : null;

    private static IReadOnlyList<HubTagUsage> Tags(JsonElement day) =>
        day.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            ? Objects(tags).Where(x => Text(x, "tagCode") is not null).Take(20)
                .Select(x => new HubTagUsage(Text(x, "tagCode")!, Amount(x, "quantity"), Amount(x, "includedQuantity"),
                    Amount(x, "billableQuantity"), Amount(x, "ratedPau"))).ToList()
            : [];

    private static HubMeteringEvent? Metering(JsonElement day) =>
        day.TryGetProperty("usageEvent", out var sent) && sent.ValueKind == JsonValueKind.Object
            ? new(Amount(sent, "quantity"), Text(sent, "dimension"), Text(sent, "status"), Amount(sent, "feePau"),
                Amount(sent, "latePau")) : null;

    // "rate_limited" is one subscription's budget at the hub; any other 429 is the limit of the key.
    private static bool KeyLimited(HttpStatusCode? status, string code) =>
        status == HttpStatusCode.TooManyRequests && code != "rate_limited";

    private static JsonElement? Object(JsonDocument? body) =>
        body?.RootElement is { ValueKind: JsonValueKind.Object } root ? root : null;

    // A null status is a hub that could not be reached.
    private async Task<(HttpStatusCode? Status, JsonDocument? Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            var content = await response.Content.ReadAsByteArrayAsync(ct);
            JsonDocument? document = null;
            try { document = JsonDocument.Parse(content); }
            catch (JsonException) { }
            return (response.StatusCode, document);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return (null, null);
        }
    }

    private static string Code(HttpStatusCode? status, JsonDocument? body)
    {
        if (status is null) return "unreachable";
        if (body?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("error", out var error) &&
            error.ValueKind == JsonValueKind.Object && Text(error, "code") is { Length: <= 80 } code &&
            code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
            return code;
        return "http_" + ((int)status).ToString(CultureInfo.InvariantCulture);
    }

    private static HubFee? Fee(JsonElement answer) =>
        answer.TryGetProperty("fee", out var fee) && fee.ValueKind == JsonValueKind.Object
            ? new(Text(fee, "accrual"), Amount(fee, "monthlyPau"), Amount(fee, "accruedPau"), Time(fee, "periodStart"),
                Time(fee, "periodEnd"))
            : null;

    private static IReadOnlyList<Allowance>? Allowances(JsonElement answer)
    {
        if (!answer.TryGetProperty("allowances", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        return list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && Text(x, "tagCode") is not null)
            .Take(20).Select(x => new Allowance(Text(x, "tagCode")!, Number(x, "includedQuantity"), Number(x, "usedQuantity"),
                Number(x, "remainingQuantity"), Number(x, "billableQuantity"), Time(x, "periodStart"), Time(x, "periodEnd")))
            .ToList();
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: <= 200 } text ? text : null;

    private static decimal Number(JsonElement element, string name) => Amount(element, name) ?? 0;

    // Absent is unknown, not zero.
    private static decimal? Amount(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDecimal(out var number) ? number : null;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        Text(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? time.ToUniversalTime() : null;

    public void Dispose() => http.Dispose();
}
