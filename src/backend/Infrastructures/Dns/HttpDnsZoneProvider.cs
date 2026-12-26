using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>An answer that is not success. Without a status the service failed and what it did is unknown.</summary>
internal sealed class DnsRefusal(DnsProviderStatus? status) : Exception("The DNS provider refused the request.")
{
    public DnsProviderStatus? Status => status;
}

/// <summary>What the adapters that speak HTTP themselves share. Record sets are read by name, the zone is checked
/// to be the one named before anything else, every write re-reads the set and is sent once, and only reads are
/// retried. No provider message leaves this class.</summary>
/// <typeparam name="TSource">The set as the provider represents it, kept to write it back unchanged.</typeparam>
public abstract class HttpDnsZoneProvider<TSource> : IDnsZoneProvider
{
    private static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(15);
    private readonly TimeSpan deadline;
    private readonly HttpClient http;
    private bool confirmed;

    private protected HttpDnsZoneProvider(string zoneName, HttpMessageHandler transport, TimeSpan? deadline)
    {
        ZoneName = zoneName;
        this.deadline = deadline ?? DefaultDeadline;
        http = new(new BoundedResponses(transport));
    }

    public string ZoneName { get; }
    public void Dispose() => http.Dispose();

    private protected sealed record Found(DnsRecordSet Set, TSource Source);

    /// <returns>The zone's name servers. Refused unless the identifier is a public zone with the expected name.</returns>
    private protected abstract Task<IReadOnlyList<string>> ZoneAsync(CancellationToken ct);
    private protected abstract Task<Found?> FindAsync(DnsRecordKey key, CancellationToken ct);
    private protected abstract Task WriteAsync(DnsSetChange change, Found? current, CancellationToken ct);
    private protected abstract Task AuthorizeAsync(HttpRequestMessage request, byte[] body, CancellationToken ct);
    /// <returns>Null for a fault of the service.</returns>
    private protected abstract DnsProviderStatus? Refused(int status, string body);

    private protected async Task<string> SendAsync(HttpMethod method, string url, CancellationToken ct, byte[]? body = null,
        string? mediaType = null)
    {
        var attempts = method == HttpMethod.Get ? 3 : 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, url);
                if (body is not null)
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType!);
                }
                await AuthorizeAsync(request, body ?? [], ct);
                using var response = await http.SendAsync(request, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                if (response.IsSuccessStatusCode) return text;
                var refused = Refused((int)response.StatusCode, text);
                if (refused is not null || attempt == attempts) throw new DnsRefusal(refused);
            }
            catch (Exception failure) when (failure is HttpRequestException or IOException && attempt < attempts) { }
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        }
    }

    /// <summary>A request with a client of its own rules, for signing in.</summary>
    private protected Task<HttpResponseMessage> SignInAsync(HttpRequestMessage request, CancellationToken ct) =>
        http.SendAsync(request, ct);

    private async Task<IReadOnlyList<string>> ConfirmAsync(CancellationToken ct)
    {
        var servers = await ZoneAsync(ct);
        confirmed = true;
        return servers;
    }

    public async Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct)
    {
        IReadOnlyList<string> servers = [];
        var status = await RunAsync(false, async token => servers = await ConfirmAsync(token), ct);
        return new(status, servers);
    }

    public async Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct)
    {
        if (!keys.All(x => InZone(x.Name))) return new(DnsProviderStatus.Unauthorized, []);
        var sets = new List<DnsRecordSet>();
        var status = await RunAsync(false, async token =>
        {
            await ConfirmAsync(token);
            foreach (var key in keys.Distinct())
                if (await FindAsync(key, token) is { } found) sets.Add(found.Set);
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
        if (change.Key.Type is not (DnsRecordType.Txt or DnsRecordType.Mx or DnsRecordType.Srv) || !InZone(change.Key.Name))
            return DnsProviderStatus.Unauthorized;
        Found? current = null;
        async Task Read(CancellationToken token)
        {
            if (!confirmed) await ConfirmAsync(token);
            current = await FindAsync(change.Key, token);
        }
        var status = await RunAsync(false, Read, ct);
        if (status != DnsProviderStatus.Success) return status;
        if (!Unchanged(current?.Set, change.Expected)) return DnsProviderStatus.Conflict;
        status = await RunAsync(true, token => WriteAsync(change, current, token), ct);
        // A refused write may only mean that the set is no longer what was sent as the condition.
        if (status is DnsProviderStatus.Unavailable or DnsProviderStatus.ZoneNotFound &&
            await RunAsync(false, Read, ct) == DnsProviderStatus.Success && !Unchanged(current?.Set, change.Expected))
            return DnsProviderStatus.Conflict;
        return status;
    }

    private static bool Unchanged(DnsRecordSet? set, DnsRecordSet? expected) => set is null ? expected is null :
        !set.Unmanaged && expected is not null && set.Version == expected.Version &&
        set.Values.Order(StringComparer.Ordinal).SequenceEqual(expected.Values.Order(StringComparer.Ordinal));

    private bool InZone(string name) => name == ZoneName || name.EndsWith("." + ZoneName, StringComparison.Ordinal) &&
        name[..^(ZoneName.Length + 1)].Split('.').All(label => label.Length is > 0 and <= 63 &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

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
        catch (DnsRefusal refusal) { return refusal.Status ?? unknown; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return unknown; }
        // Unreachable, too large or not in the documented shape.
        catch (Exception failure) when (failure is HttpRequestException or IOException or JsonException or XmlException or
            InvalidOperationException or FormatException or KeyNotFoundException or OverflowException)
        {
            return unknown;
        }
    }
}
