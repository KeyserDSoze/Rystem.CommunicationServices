using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns.GoogleCloudDns;

/// <summary>A public Cloud DNS managed zone, written as <c>google/{project}/{managed zone}/{zone name}</c>.</summary>
public sealed partial record GoogleCloudDnsZone(string Project, string ManagedZone, string ZoneName)
{
    [GeneratedRegex(@"\Agoogle/(?<project>[a-z][a-z0-9-]{4,28}[a-z0-9])/(?<managed>[a-z]([a-z0-9-]{0,61}[a-z0-9])?|[0-9]{1,20})/" +
        @"(?<zone>[A-Za-z0-9._-]{3,253})\z")]
    private static partial Regex Format();

    public static GoogleCloudDnsZone? Parse(string? value)
    {
        var match = value is null ? null : Format().Match(value);
        return match is { Success: true } && ZoneText.Zone(match.Groups["zone"].Value) is { } zone
            ? new(match.Groups["project"].Value, match.Groups["managed"].Value, zone) : null;
    }

    public override string ToString() => $"google/{Project}/{ManagedZone}/{ZoneName}";
}

/// <summary>The Cloud DNS v1 API with a service account. A change is atomic and its deletions must match what is
/// in the zone, so it fails whenever the set changed in between. Values that stay are sent back as they were.</summary>
public sealed class GoogleCloudDnsZoneProvider : HttpDnsZoneProvider<GoogleCloudDnsZoneProvider.Source>
{
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string Scope = "https://www.googleapis.com/auth/ndev.clouddns.readwrite";
    private readonly string url;
    private readonly GoogleServiceAccount account;
    private readonly TimeProvider clock;
    private string? token;

    public GoogleCloudDnsZoneProvider(GoogleCloudDnsZone zone, GoogleServiceAccount account, HttpMessageHandler transport,
        TimeProvider? clock = null, TimeSpan? deadline = null) : base(zone.ZoneName, transport, deadline)
    {
        url = $"https://dns.googleapis.com/dns/v1/projects/{zone.Project}/managedZones/{zone.ManagedZone}";
        (this.account, this.clock) = (account, clock ?? TimeProvider.System);
    }

    /// <param name="Set">The record set as Google returned it, sent back as the deletion.</param>
    public sealed record Source(JsonObject Set, IReadOnlyList<string> Raw, IReadOnlyList<string> Values);

    private protected override async Task AuthorizeAsync(HttpRequestMessage request, byte[] body, CancellationToken ct)
    {
        token ??= await TokenAsync(ct);
        request.Headers.Authorization = new("Bearer", token);
    }

    // A provider lives for one operation, far shorter than the token. Nothing of the zone is sent while signing in,
    // so every failure here means nothing was written.
    private async Task<string> TokenAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = account.Assertion(TokenEndpoint, Scope, clock.GetUtcNow())
                })
            };
            using var response = await SignInAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new DnsRefusal((int)response.StatusCode switch
                {
                    429 => DnsProviderStatus.RateLimited,
                    >= 400 and < 500 => DnsProviderStatus.Unauthorized,
                    _ => DnsProviderStatus.Unavailable
                });
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.GetProperty("access_token").GetString()!;
        }
        catch (Exception failure) when (failure is HttpRequestException or IOException or JsonException or KeyNotFoundException
            or InvalidOperationException)
        {
            throw new DnsRefusal(DnsProviderStatus.Unavailable);
        }
    }

    private protected override DnsProviderStatus? Refused(int status, string body) => status switch
    {
        401 => DnsProviderStatus.Unauthorized,
        403 => Reason(body) is "rateLimitExceeded" or "userRateLimitExceeded" or "quotaExceeded"
            ? DnsProviderStatus.RateLimited : DnsProviderStatus.Unauthorized,
        404 => DnsProviderStatus.ZoneNotFound,
        409 or 412 => DnsProviderStatus.Conflict,
        429 => DnsProviderStatus.RateLimited,
        >= 500 => null,
        _ => DnsProviderStatus.Unavailable
    };

    private static string? Reason(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("error").GetProperty("errors")[0].GetProperty("reason").GetString();
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or KeyNotFoundException
            or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private protected override async Task<IReadOnlyList<string>> ZoneAsync(CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await SendAsync(HttpMethod.Get, url, ct));
        var zone = document.RootElement;
        if (ZoneText.Name(zone.GetProperty("dnsName").GetString()!) != ZoneName ||
            zone.TryGetProperty("visibility", out var visibility) && visibility.GetString() != "public")
            throw new DnsRefusal(DnsProviderStatus.ZoneNotFound);
        return zone.GetProperty("nameServers").EnumerateArray().Select(x => ZoneText.Name(x.GetString()!)).ToArray();
    }

    private protected override async Task<Found?> FindAsync(DnsRecordKey key, CancellationToken ct)
    {
        var type = key.Type.ToString().ToUpperInvariant();
        var answer = JsonNode.Parse(await SendAsync(HttpMethod.Get,
            $"{url}/rrsets?name={Uri.EscapeDataString(key.Name + ".")}&type={type}", ct));
        var set = answer?["rrsets"]?.AsArray().OfType<JsonObject>().FirstOrDefault(x =>
            ZoneText.Name(x["name"]?.GetValue<string>() ?? "") == key.Name && x["type"]?.GetValue<string>() == type);
        if (set is null) return null;
        var raw = set["rrdatas"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
        var values = raw.Select(x => key.Type switch
        {
            DnsRecordType.Txt => ZoneText.Unquote(x, 10),
            DnsRecordType.Mx => x.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var preference, var exchange]
                ? ZoneText.Mx(preference, exchange) : x,
            DnsRecordType.Srv => ZoneText.Srv(x),
            _ => ZoneText.Name(x)
        }).ToArray();
        var ttl = set["ttl"]?.GetValue<int>() ?? 0;
        return new(new(key, ttl, values, ttl + "\n" + string.Join('\n', raw.Order(StringComparer.Ordinal)),
            set["routingPolicy"] is not null), new(set, raw, values));
    }

    private protected override async Task WriteAsync(DnsSetChange change, Found? current, CancellationToken ct)
    {
        var source = current?.Source;
        var next = (source?.Raw ?? []).Zip(source?.Values ?? [])
            .Where(x => !ZoneText.Holds(change.Remove, change.Key.Type, x.Second)).Select(x => x.First).ToList();
        next.AddRange(change.Add.Where(x => !ZoneText.Holds(source?.Values ?? [], change.Key.Type, x))
            .Select(x => change.Key.Type == DnsRecordType.Txt ? ZoneText.Quote(x, 10) : x + "."));
        var body = new JsonObject();
        if (source is not null) body["deletions"] = new JsonArray(source.Set.DeepClone());
        if (next.Count > 0)
            body["additions"] = new JsonArray(new JsonObject
            {
                ["name"] = change.Key.Name + ".", ["type"] = change.Key.Type.ToString().ToUpperInvariant(),
                ["ttl"] = source is null ? change.Ttl : current!.Set.Ttl,
                ["rrdatas"] = new JsonArray(next.Select(x => (JsonNode)x).ToArray())
            });
        if (body.Count == 0) return;
        await SendAsync(HttpMethod.Post, url + "/changes", ct, JsonSerializer.SerializeToUtf8Bytes(body), "application/json");
    }
}
