using System.Text.Json;
using System.Text.RegularExpressions;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns.Cloudflare;

/// <summary>A Cloudflare zone, written as <c>cloudflare/{zone ID}/{zone name}</c>.</summary>
public sealed partial record CloudflareZone(string ZoneId, string ZoneName)
{
    [GeneratedRegex(@"\Acloudflare/(?<id>[0-9a-f]{32})/(?<zone>[A-Za-z0-9._-]{3,253})\z")]
    private static partial Regex Format();

    public static CloudflareZone? Parse(string? value)
    {
        var match = value is null ? null : Format().Match(value);
        return match is { Success: true } && ZoneText.Zone(match.Groups["zone"].Value) is { } zone
            ? new(match.Groups["id"].Value, zone) : null;
    }

    public override string ToString() => $"cloudflare/{ZoneId}/{ZoneName}";
}

/// <summary>Cloudflare's v4 API with a token for one zone. Records are one value each, so a change is one atomic
/// batch that deletes by record ID and creates. The API has no conditional write: the set is re-read just before,
/// and only a deletion fails when somebody else acted in between.</summary>
public sealed class CloudflareDnsZoneProvider : HttpDnsZoneProvider<IReadOnlyList<CloudflareDnsZoneProvider.Record>>
{
    private const string Api = "https://api.cloudflare.com/client/v4/zones/";
    private const string Comment = "Managed by the mail platform";
    private const int PageSize = 100;
    private const int MaximumPages = 5;
    private readonly CloudflareZone zone;
    private readonly string token;

    public CloudflareDnsZoneProvider(CloudflareZone zone, string apiToken, HttpMessageHandler transport, TimeSpan? deadline = null)
        : base(zone.ZoneName, transport, deadline) => (this.zone, token) = (zone, apiToken);

    public sealed record Record(string Id, string Value);

    private protected override Task AuthorizeAsync(HttpRequestMessage request, byte[] body, CancellationToken ct)
    {
        request.Headers.Authorization = new("Bearer", token);
        return Task.CompletedTask;
    }

    private protected override DnsProviderStatus? Refused(int status, string body) => status switch
    {
        401 or 403 => DnsProviderStatus.Unauthorized,
        404 => DnsProviderStatus.ZoneNotFound,
        429 => DnsProviderStatus.RateLimited,
        >= 500 => null,
        // Cloudflare answers 400 for some tokens it cannot read and for identifiers it cannot route.
        _ => Codes(body).Any(x => x is 6003 or 6111 or 9106 or 9109 or 10000) ? DnsProviderStatus.Unauthorized
            : Codes(body).Contains(7003) ? DnsProviderStatus.ZoneNotFound : DnsProviderStatus.Unavailable
    };

    private static int[] Codes(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("errors").EnumerateArray().Select(x => x.GetProperty("code").GetInt32()).ToArray();
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return [];
        }
    }

    private static JsonDocument Envelope(string body)
    {
        var document = JsonDocument.Parse(body);
        if (document.RootElement.GetProperty("success").GetBoolean()) return document;
        document.Dispose();
        throw new DnsRefusal(DnsProviderStatus.Unavailable);
    }

    private protected override async Task<IReadOnlyList<string>> ZoneAsync(CancellationToken ct)
    {
        using var document = Envelope(await SendAsync(HttpMethod.Get, Api + zone.ZoneId, ct));
        var result = document.RootElement.GetProperty("result");
        if (ZoneText.Name(result.GetProperty("name").GetString()!) != ZoneName) throw new DnsRefusal(DnsProviderStatus.ZoneNotFound);
        return result.GetProperty("name_servers").EnumerateArray().Select(x => ZoneText.Name(x.GetString()!)).ToArray();
    }

    private protected override async Task<Found?> FindAsync(DnsRecordKey key, CancellationToken ct)
    {
        var records = new List<Record>();
        var ttl = 0;
        var unmanaged = false;
        for (var page = 1; ; page++)
        {
            using var document = Envelope(await SendAsync(HttpMethod.Get, $"{Api}{zone.ZoneId}/dns_records?name.exact=" +
                $"{Uri.EscapeDataString(key.Name)}&type={Type(key.Type)}&page={page}&per_page={PageSize}", ct));
            foreach (var item in document.RootElement.GetProperty("result").EnumerateArray())
            {
                if (ZoneText.Name(item.GetProperty("name").GetString()!) != key.Name ||
                    item.GetProperty("type").GetString() != Type(key.Type)) continue;
                var content = item.GetProperty("content").GetString()!;
                // The content of a service record leaves out its priority; its parts are all in "data".
                string Service()
                {
                    var data = item.GetProperty("data");
                    int Part(string name) => data.GetProperty(name).GetInt32();
                    return $"{Part("priority")} {Part("weight")} {Part("port")} {ZoneText.Name(data.GetProperty("target").GetString()!)}";
                }
                records.Add(new(item.GetProperty("id").GetString()!, key.Type switch
                {
                    DnsRecordType.Txt => ZoneText.Unquote(content, 10),
                    DnsRecordType.Mx => ZoneText.Mx(item.GetProperty("priority").GetInt32().ToString(), content),
                    DnsRecordType.Srv => Service(),
                    _ => ZoneText.Name(content)
                }));
                ttl = item.GetProperty("ttl").GetInt32();
                unmanaged |= Flag(item, "proxied") || item.TryGetProperty("meta", out var meta) &&
                    (Flag(meta, "read_only") || Flag(meta, "email_routing"));
            }
            if (page >= document.RootElement.GetProperty("result_info").GetProperty("total_pages").GetInt32()) break;
            // A set this large is not one the platform can safely rewrite.
            if (page == MaximumPages) throw new DnsRefusal(DnsProviderStatus.Unavailable);
        }
        return records.Count == 0 ? null : new(new(key, ttl, records.Select(x => x.Value).ToArray(),
            string.Join(',', records.Select(x => x.Id).Order(StringComparer.Ordinal)), unmanaged), records);
    }

    private static bool Flag(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private protected override async Task WriteAsync(DnsSetChange change, Found? current, CancellationToken ct)
    {
        var records = current?.Source ?? [];
        var deletes = records.Where(x => ZoneText.Holds(change.Remove, change.Key.Type, x.Value))
            .Select(x => new Dictionary<string, object> { ["id"] = x.Id }).ToArray();
        var posts = change.Add.Where(x => !ZoneText.Holds(records.Select(r => r.Value), change.Key.Type, x)).Select(value =>
        {
            var record = new Dictionary<string, object>
            {
                ["type"] = Type(change.Key.Type), ["name"] = change.Key.Name, ["ttl"] = current?.Set.Ttl ?? change.Ttl,
                ["proxied"] = false, ["comment"] = Comment
            };
            if (change.Key.Type == DnsRecordType.Mx)
            {
                var parts = value.Split(' ');
                record["priority"] = int.Parse(parts[0]);
                record["content"] = parts[1];
            }
            else if (change.Key.Type == DnsRecordType.Srv)
            {
                var parts = value.Split(' ');
                record["data"] = new Dictionary<string, object>
                {
                    ["priority"] = int.Parse(parts[0]), ["weight"] = int.Parse(parts[1]), ["port"] = int.Parse(parts[2]),
                    ["target"] = parts[3]
                };
            }
            else record["content"] = ZoneText.Quote(value, null);
            return record;
        }).ToArray();
        if (deletes.Length == 0 && posts.Length == 0) return;
        var batch = new Dictionary<string, object>();
        if (deletes.Length > 0) batch["deletes"] = deletes;
        if (posts.Length > 0) batch["posts"] = posts;
        using var document = Envelope(await SendAsync(HttpMethod.Post, $"{Api}{zone.ZoneId}/dns_records/batch", ct,
            JsonSerializer.SerializeToUtf8Bytes(batch), "application/json"));
    }

    private static string Type(DnsRecordType type) => type.ToString().ToUpperInvariant();
}
