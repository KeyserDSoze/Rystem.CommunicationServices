using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>A generated DKIM key with its lifecycle state.</summary>
public sealed record DkimDnsKey(Guid Id, string Name, string Value, string State);

public static class DesiredDnsRecords
{
    private const string DmarcDefault = "v=DMARC1; p=none";

    /// <remarks>Capabilities add no record yet: inbound and mailbox records come with features 004 and 009.</remarks>
    public static IReadOnlyList<DesiredDnsRecord> Compose(DomainRegistration domain, IReadOnlyList<DkimDnsKey> keys,
        IReadOnlyList<SenderDnsRequirement> sending, DomainMailCapabilities capabilities)
    {
        var records = new List<DesiredDnsRecord>
        {
            new("ownership", DnsPurpose.Ownership, domain.TxtName, DnsRecordType.Txt, domain.TxtValue, DnsRequirement.Required)
        };
        if (domain is not { Claimed: true, Verified: true, Enabled: true, PolicyAllowed: true }) return records;
        foreach (var key in keys.Where(x => x.State is "pending" or "active" or "retiring"))
            records.Add(new("dkim:" + key.Id, DnsPurpose.Dkim, key.Name, DnsRecordType.Txt, key.Value,
                key.State == "retiring" ? DnsRequirement.Recommended : DnsRequirement.Required, Key: new(key.Id, key.State)));
        foreach (var need in sending)
        {
            var requirement = need.Required ? DnsRequirement.Required : DnsRequirement.Recommended;
            records.Add(need.Kind == SenderDnsRequirementKind.Spf
                ? new("spf", DnsPurpose.Spf, need.Name, DnsRecordType.Txt,
                    need.SpfInclude is null ? null : SpfRecord.Default(need.SpfInclude), requirement, SpfInclude: need.SpfInclude)
                : new("dmarc", DnsPurpose.Dmarc, need.Name, DnsRecordType.Txt, DmarcDefault, requirement));
        }
        return records;
    }

    /// <summary>The name to type where the DNS service appends the zone: "@" for the zone itself.</summary>
    public static string RelativeName(string name, string zone) =>
        name == zone ? "@" : name.EndsWith("." + zone, StringComparison.Ordinal) ? name[..^(zone.Length + 1)] : name;
}
