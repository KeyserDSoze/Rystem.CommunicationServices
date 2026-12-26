using System.Text;
using System.Text.RegularExpressions;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.ResourceManager;
using Azure.ResourceManager.Dns;
using Azure.ResourceManager.Dns.Models;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

/// <summary>A public Azure DNS zone named by its resource ID. Nothing else of the ID reaches a URL.</summary>
public sealed partial record AzureDnsZoneId(Guid SubscriptionId, string ResourceGroup, string ZoneName)
{
    [GeneratedRegex(@"\A/subscriptions/(?<subscription>[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12})" +
        @"/resource[gG]roups/(?<group>[A-Za-z0-9_().-]{1,90})/providers/(?i:Microsoft\.Network/dnsZones)/(?<zone>[A-Za-z0-9._-]{3,253})\z")]
    private static partial Regex Format();

    public static AzureDnsZoneId? Parse(string? value)
    {
        var match = value is null ? null : Format().Match(value);
        if (match is not { Success: true }) return null;
        var group = match.Groups["group"].Value;
        var zone = match.Groups["zone"].Value.ToLowerInvariant();
        var labels = zone.Split('.');
        return group[^1] != '.' && labels.Length >= 2 && labels.All(x => x.Length is > 0 and <= 63)
            ? new(Guid.Parse(match.Groups["subscription"].Value), group, zone) : null;
    }

    public override string ToString() =>
        $"/subscriptions/{SubscriptionId}/resourceGroups/{ResourceGroup}/providers/Microsoft.Network/dnsZones/{ZoneName}";
}

/// <summary>Azure DNS through Azure Resource Manager in the public cloud. Record sets are read by name, never
/// listed. Every write re-reads the set and is conditional on its etag; a write is sent once.</summary>
public sealed class AzureDnsZoneProvider : IDnsZoneProvider
{
    private static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(15);
    private readonly AzureDnsZoneId zone;
    private readonly TimeSpan deadline;
    private readonly HttpClient http;
    private readonly DnsZoneResource reader;
    private readonly DnsZoneResource writer;

    /// <param name="deadline">The longest one operation may take, retries and sign-in included.</param>
    public AzureDnsZoneProvider(AzureDnsZoneId zone, TokenCredential credential, HttpMessageHandler transport,
        TimeSpan? deadline = null)
    {
        this.zone = zone;
        this.deadline = deadline ?? DefaultDeadline;
        http = new(new BoundedResponses(transport));
        reader = Zone(credential, 2);
        writer = Zone(credential, 0);
    }

    public string ZoneName => zone.ZoneName;
    public void Dispose() => http.Dispose();

    private DnsZoneResource Zone(TokenCredential credential, int retries)
    {
        var options = new ArmClientOptions
        {
            Environment = ArmEnvironment.AzurePublicCloud,
            Transport = new HttpClientTransport(http),
            RetryPolicy = new NoThrottleRetry(retries)
        };
        options.Retry.NetworkTimeout = deadline;
        options.Diagnostics.IsLoggingContentEnabled = false;
        return new ArmClient(credential, zone.SubscriptionId.ToString(), options).GetDnsZoneResource(
            DnsZoneResource.CreateResourceIdentifier(zone.SubscriptionId.ToString(), zone.ResourceGroup, zone.ZoneName));
    }

    // A throttled request is reported at once: waiting as long as Azure asks would outlast the caller.
    private sealed class NoThrottleRetry(int retries) : RetryPolicy(retries,
        DelayStrategy.CreateFixedDelayStrategy(TimeSpan.FromMilliseconds(200)))
    {
        protected override bool ShouldRetry(HttpMessage message, Exception? exception) =>
            !Throttled(message) && base.ShouldRetry(message, exception);
        protected override ValueTask<bool> ShouldRetryAsync(HttpMessage message, Exception? exception) =>
            Throttled(message) ? ValueTask.FromResult(false) : base.ShouldRetryAsync(message, exception);
        private static bool Throttled(HttpMessage message) => message.HasResponse && message.Response.Status == 429;
    }

    public async Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct)
    {
        IReadOnlyList<string> servers = [];
        var status = await RunAsync(false, async token =>
        {
            var found = (await reader.GetAsync(token)).Value.Data;
            servers = found.NameServers.Select(Name).ToArray();
        }, ct);
        return new(status, servers);
    }

    public async Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct)
    {
        if (!keys.All(x => Relative(x.Name) is not null)) return new(DnsProviderStatus.Unauthorized, []);
        var sets = new List<DnsRecordSet>();
        var status = await RunAsync(false, async token =>
        {
            // A missing zone and a missing record set both answer 404.
            await reader.GetAsync(token);
            foreach (var key in keys.Distinct())
                if (await FindAsync(reader, key, token) is { } found) sets.Add(found.Set);
        }, ct);
        return new(status, status == DnsProviderStatus.Success ? sets : []);
    }

    public async Task<DnsApplyResult> ApplyAsync(IReadOnlyList<DnsSetChange> changes, CancellationToken ct)
    {
        var results = new List<DnsChangeResult>(changes.Count);
        foreach (var change in changes) results.Add(new(change.Key, await ApplyAsync(change, ct)));
        return new(results);
    }

    private async Task<DnsProviderStatus> ApplyAsync(DnsSetChange change, CancellationToken ct)
    {
        if (change.Key.Type is not (DnsRecordType.Txt or DnsRecordType.Mx or DnsRecordType.Srv) || Relative(change.Key.Name) is null)
            return DnsProviderStatus.Unauthorized;
        Found? current = null;
        var status = await RunAsync(false, async token => current = await FindAsync(reader, change.Key, token), ct);
        if (status != DnsProviderStatus.Success) return status;
        var set = current?.Set;
        if (set?.Unmanaged == true || set?.Version != change.Expected?.Version ||
            set is not null && !set.Values.Order(StringComparer.Ordinal)
                .SequenceEqual(change.Expected!.Values.Order(StringComparer.Ordinal)))
            return DnsProviderStatus.Conflict;
        return await RunAsync(true, token => WriteAsync(change, current, token), ct);
    }

    private async Task WriteAsync(DnsSetChange change, Found? current, CancellationToken ct)
    {
        var name = Relative(change.Key.Name)!;
        ETag? match = current is null ? null : new ETag(current.Set.Version!);
        var absent = current is null ? "*" : null;
        if (change.Key.Type == DnsRecordType.Txt)
        {
            var data = current?.Txt ?? new DnsTxtRecordData { TtlInSeconds = change.Ttl };
            foreach (var record in data.DnsTxtRecords.Where(x => change.Remove.Contains(string.Concat(x.Values), StringComparer.Ordinal)).ToArray())
                data.DnsTxtRecords.Remove(record);
            foreach (var value in change.Add.Where(x => !data.DnsTxtRecords.Any(r => string.Concat(r.Values) == x)))
            {
                var record = new DnsTxtRecordInfo();
                foreach (var segment in Segments(value)) record.Values.Add(segment);
                data.DnsTxtRecords.Add(record);
            }
            if (data.DnsTxtRecords.Count == 0)
                await (await writer.GetDnsTxtRecordAsync(name, ct)).Value.DeleteAsync(WaitUntil.Completed, match, ct);
            else await writer.GetDnsTxtRecords().CreateOrUpdateAsync(WaitUntil.Completed, name, data, match, absent, ct);
        }
        else if (change.Key.Type == DnsRecordType.Srv)
        {
            var data = current?.Srv ?? new DnsSrvRecordData { TtlInSeconds = change.Ttl };
            foreach (var record in data.DnsSrvRecords.Where(x => change.Remove.Contains(Srv(x), StringComparer.OrdinalIgnoreCase)).ToArray())
                data.DnsSrvRecords.Remove(record);
            foreach (var value in change.Add.Where(x => !data.DnsSrvRecords.Any(r => Srv(r).Equals(x, StringComparison.OrdinalIgnoreCase))))
            {
                var parts = value.Split(' ');
                data.DnsSrvRecords.Add(new()
                {
                    Priority = int.Parse(parts[0]), Weight = int.Parse(parts[1]), Port = int.Parse(parts[2]), Target = parts[3] + "."
                });
            }
            if (data.DnsSrvRecords.Count == 0)
                await (await writer.GetDnsSrvRecordAsync(name, ct)).Value.DeleteAsync(WaitUntil.Completed, match, ct);
            else await writer.GetDnsSrvRecords().CreateOrUpdateAsync(WaitUntil.Completed, name, data, match, absent, ct);
        }
        else
        {
            var data = current?.Mx ?? new DnsMXRecordData { TtlInSeconds = change.Ttl };
            foreach (var record in data.DnsMXRecords.Where(x => change.Remove.Contains(Mx(x), StringComparer.OrdinalIgnoreCase)).ToArray())
                data.DnsMXRecords.Remove(record);
            foreach (var value in change.Add.Where(x => !data.DnsMXRecords.Any(r => Mx(r).Equals(x, StringComparison.OrdinalIgnoreCase))))
            {
                var parts = value.Split(' ');
                data.DnsMXRecords.Add(new() { Preference = short.Parse(parts[0]), Exchange = parts[1] + "." });
            }
            if (data.DnsMXRecords.Count == 0)
                await (await writer.GetDnsMXRecordAsync(name, ct)).Value.DeleteAsync(WaitUntil.Completed, match, ct);
            else await writer.GetDnsMXRecords().CreateOrUpdateAsync(WaitUntil.Completed, name, data, match, absent, ct);
        }
    }

    private sealed record Found(DnsRecordSet Set, DnsTxtRecordData? Txt = null, DnsMXRecordData? Mx = null,
        DnsSrvRecordData? Srv = null);

    private async Task<Found?> FindAsync(DnsZoneResource from, DnsRecordKey key, CancellationToken ct)
    {
        var name = Relative(key.Name)!;
        try
        {
            switch (key.Type)
            {
                case DnsRecordType.Txt:
                    var txt = (await from.GetDnsTxtRecordAsync(name, ct)).Value.Data;
                    return new(Set(key, txt.TtlInSeconds, txt.DnsTxtRecords.Select(x => string.Concat(x.Values)), txt.ETag,
                        txt.TargetResourceId), Txt: txt);
                case DnsRecordType.Mx:
                    var mx = (await from.GetDnsMXRecordAsync(name, ct)).Value.Data;
                    return new(Set(key, mx.TtlInSeconds, mx.DnsMXRecords.Select(Mx), mx.ETag, mx.TargetResourceId), Mx: mx);
                case DnsRecordType.Srv:
                    var srv = (await from.GetDnsSrvRecordAsync(name, ct)).Value.Data;
                    return new(Set(key, srv.TtlInSeconds, srv.DnsSrvRecords.Select(Srv), srv.ETag, srv.TargetResourceId), Srv: srv);
                case DnsRecordType.Cname:
                    var cname = (await from.GetDnsCnameRecordAsync(name, ct)).Value.Data;
                    return new(Set(key, cname.TtlInSeconds, cname.Cname is { } target ? [Name(target)] : [], cname.ETag,
                        cname.TargetResourceId));
                case DnsRecordType.Ns:
                    var ns = (await from.GetDnsNSRecordAsync(name, ct)).Value.Data;
                    return new(Set(key, ns.TtlInSeconds, ns.DnsNSRecords.Select(x => Name(x.DnsNSDomainName)), ns.ETag, null));
                default:
                    throw new NotSupportedException("The record type is not used.");
            }
        }
        catch (RequestFailedException failure) when (failure.Status == 404) { return null; }
    }

    private static DnsRecordSet Set(DnsRecordKey key, long? ttl, IEnumerable<string> values, ETag? etag,
        ResourceIdentifier? target) => new(key, (int)Math.Clamp(ttl ?? 0, 0, int.MaxValue), values.ToArray(),
        etag?.ToString(), !string.IsNullOrEmpty(target?.ToString()));

    private static string Name(string value) => value.TrimEnd('.').ToLowerInvariant();
    private static string Mx(DnsMXRecordInfo record) => $"{record.Preference} {Name(record.Exchange)}";
    private static string Srv(DnsSrvRecordInfo record) =>
        $"{record.Priority} {record.Weight} {record.Port} {Name(record.Target)}";

    /// <summary>A TXT character-string holds 255 bytes; a value is split only there.</summary>
    private static IEnumerable<string> Segments(string value)
    {
        var segment = new StringBuilder();
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 255)
            {
                yield return segment.ToString();
                segment.Clear();
                bytes = 0;
            }
            segment.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        yield return segment.ToString();
    }

    private string? Relative(string name) => name == zone.ZoneName ? "@" :
        name.EndsWith("." + zone.ZoneName, StringComparison.Ordinal) &&
        name[..^(zone.ZoneName.Length + 1)].Split('.').All(label => label.Length is > 0 and <= 63 &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ? name[..^(zone.ZoneName.Length + 1)] : null;

    // Provider answers are reduced to a status here: no message of theirs reaches a caller or a log.
    private async Task<DnsProviderStatus> RunAsync(bool writing, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(deadline);
        var unknown = writing ? DnsProviderStatus.Uncertain : DnsProviderStatus.Unavailable;
        try
        {
            await work(limit.Token);
            return DnsProviderStatus.Success;
        }
        catch (RequestFailedException failure)
        {
            return failure.Status switch
            {
                401 or 403 => DnsProviderStatus.Unauthorized,
                404 => DnsProviderStatus.ZoneNotFound,
                409 or 412 => DnsProviderStatus.Conflict,
                429 => DnsProviderStatus.RateLimited,
                >= 400 and < 500 => DnsProviderStatus.Unavailable,
                _ => unknown
            };
        }
        // No token, so nothing was sent to the zone.
        catch (CredentialUnavailableException) { return DnsProviderStatus.Unavailable; }
        catch (AuthenticationFailedException failure)
        {
            return Transport(failure) ? DnsProviderStatus.Unavailable : DnsProviderStatus.Unauthorized;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return unknown; }
        catch (Exception failure) when (Transport(failure) || failure is AggregateException or System.Text.Json.JsonException)
        {
            return unknown;
        }
    }

    private static bool Transport(Exception? failure)
    {
        for (; failure is not null; failure = failure.InnerException)
            if (failure is HttpRequestException or IOException or OperationCanceledException ||
                failure is RequestFailedException { Status: 0 or >= 500 }) return true;
        return false;
    }
}
