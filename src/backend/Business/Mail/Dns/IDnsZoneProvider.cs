using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <summary>A name and type in a zone. Names are ASCII lower-case without a trailing dot.</summary>
public sealed record DnsRecordKey(string Name, DnsRecordType Type);

/// <summary>The record set at a key. TXT values are whole strings and MX values "preference exchange".</summary>
/// <param name="Version">The provider's conditional-write token, when it has one.</param>
/// <param name="Unmanaged">An alias, proxy or routing policy: read, never written.</param>
public sealed record DnsRecordSet(DnsRecordKey Key, int Ttl, IReadOnlyList<string> Values, string? Version = null,
    bool Unmanaged = false);

/// <summary>Values to add to and remove from one record set; every other value stays.</summary>
/// <param name="Expected">The set the change was computed from, or null when the set must not exist.</param>
public sealed record DnsSetChange(DnsRecordKey Key, int Ttl, IReadOnlyList<string> Add, IReadOnlyList<string> Remove,
    DnsRecordSet? Expected);

/// <summary>Uncertain means a write was sent and its outcome is unknown.</summary>
public enum DnsProviderStatus { Success, Unauthorized, ZoneNotFound, Conflict, RateLimited, Unavailable, Uncertain }

public sealed record DnsZoneInfo(DnsProviderStatus Status, IReadOnlyList<string> NameServers);

/// <summary>The requested sets that exist. They are meaningful only on success.</summary>
public sealed record DnsReadResult(DnsProviderStatus Status, IReadOnlyList<DnsRecordSet> Sets);

public sealed record DnsChangeResult(DnsRecordKey Key, DnsProviderStatus Status);

public sealed record DnsApplyResult(IReadOnlyList<DnsChangeResult> Changes);

/// <summary>One authorized zone at a provider. Sets are read by key; the zone is never listed, so unrelated
/// records are not seen.</summary>
public interface IDnsZoneProvider : IDisposable
{
    string ZoneName { get; }
    Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct);
    Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct);
    /// <returns>One result per change, in order. A change that fails does not stop the others.</returns>
    Task<DnsApplyResult> ApplyAsync(IReadOnlyList<DnsSetChange> changes, CancellationToken ct);
}
