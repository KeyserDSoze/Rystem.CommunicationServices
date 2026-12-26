namespace Rystem.CommunicationServices.Domains.Mail.Dns;

public enum DnsPurpose { Ownership, Dkim, Spf, Dmarc, ReturnPath, Inbound, ClientDiscovery }
public enum DnsRequirement { Required, Recommended }

/// <summary>A DKIM key behind a selector record: pending, active or retiring.</summary>
public sealed record DkimRecordKey(Guid Id, string State);

/// <summary>A record the organization is asked to publish. A null value cannot be computed yet.</summary>
public sealed record DesiredDnsRecord(string Id, DnsPurpose Purpose, string Name, DnsRecordType Type, string? Value,
    DnsRequirement Requirement, int Ttl = DesiredDnsRecord.DefaultTtl, DkimRecordKey? Key = null, string? SpfInclude = null)
{
    public const int DefaultTtl = 3600;
}
