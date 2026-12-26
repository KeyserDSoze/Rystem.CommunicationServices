using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>A generated DKIM key with its lifecycle state.</summary>
public sealed record DkimDnsKey(Guid Id, string Name, string Value, string State);

public static class DesiredDnsRecords
{
    private const string DmarcDefault = "v=DMARC1; p=none";
    private const string ReturnPathPreference = "10";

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
        records.AddRange(sending.Select(ForSending));
        // Every message for the domain then arrives here: no other exchanger may stay beside it.
        if (capabilities.Inbound)
            records.Add(new("inbound_mx", DnsPurpose.Inbound, domain.Name, DnsRecordType.Mx,
                capabilities.InboundHost is null ? null : ReturnPathPreference + " " + capabilities.InboundHost, DnsRequirement.Required));
        records.AddRange(ForClients(domain.Name, capabilities));
        return records;
    }

    // Mail programs find the servers by service records (RFC 6186, RFC 8314) and Outlook by the autodiscover one.
    // Settings can always be typed by hand, so nothing waits for them. Only TLS ports are named.
    private static IEnumerable<DesiredDnsRecord> ForClients(string domain, DomainMailCapabilities capabilities)
    {
        DesiredDnsRecord Service(string id, string name, int weight, int port, string host) => new(id, DnsPurpose.ClientDiscovery,
            name + "._tcp." + domain, DnsRecordType.Srv, $"0 {weight} {port} {host}", DnsRequirement.Recommended);
        if (capabilities is { Imap: true, ImapHost: { } imap }) yield return Service("srv_imaps", "_imaps", 1, 993, imap);
        if (capabilities is { Submission: true, SubmissionHost: { } smtp })
        {
            yield return Service("srv_submissions", "_submissions", 1, 465, smtp);
            yield return Service("srv_submission", "_submission", 1, 587, smtp);
        }
        if (capabilities is { Autodiscovery: true, AutodiscoverHost: { } web })
            yield return Service("srv_autodiscover", "_autodiscover", 0, 443, web);
    }

    public static DesiredDnsRecord ForSending(SenderDnsRequirement need)
    {
        var requirement = need.Required ? DnsRequirement.Required : DnsRequirement.Recommended;
        return need.Kind switch
        {
            SenderDnsRequirementKind.ReturnPathMx => new("return_mx", DnsPurpose.ReturnPath, need.Name, DnsRecordType.Mx,
                need.Host is null ? null : ReturnPathPreference + " " + need.Host, requirement),
            SenderDnsRequirementKind.Spf => new("spf", DnsPurpose.Spf, need.Name, DnsRecordType.Txt,
                need.SpfInclude is null ? null : SpfRecord.Default(need.SpfInclude), requirement, SpfInclude: need.SpfInclude),
            _ => new("dmarc", DnsPurpose.Dmarc, need.Name, DnsRecordType.Txt, DmarcDefault, requirement)
        };
    }

    /// <summary>The name to type where the DNS service appends the zone: "@" for the zone itself.</summary>
    public static string RelativeName(string name, string zone) =>
        name == zone ? "@" : name.EndsWith("." + zone, StringComparison.Ordinal) ? name[..^(zone.Length + 1)] : name;
}
