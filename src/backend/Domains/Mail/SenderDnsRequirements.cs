using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>What sending needs in the sender's domain, for a relay keeping the From address as envelope sender and
/// for direct delivery.</summary>
public enum SenderDnsRequirementKind { Spf, Dmarc, ReturnPathMx }

public sealed record SenderDnsRequirement(SenderDnsRequirementKind Kind, string Name, bool Required, string? SpfInclude = null, string? Host = null);

public static class SenderDnsRequirements
{
    /// <summary>The include that authorizes the selected relay, or null when it is not known.</summary>
    public static string? RelayInclude(TransportKind? selected, string? platformInclude, string? tenantInclude) => selected switch
    {
        TransportKind.PlatformRelay => platformInclude,
        TransportKind.TenantRelay => tenantInclude,
        _ => null
    };

    // For a relay, DKIM is required to send; SPF and DMARC are recommended (specification 002).
    public static IReadOnlyList<SenderDnsRequirement> ForRelay(string domain, string? spfInclude) =>
    [
        new(SenderDnsRequirementKind.Spf, domain, false, spfInclude),
        new(SenderDnsRequirementKind.Dmarc, "_dmarc." + domain, false)
    ];


    /// <summary>A relay in aligned mode sends from the return-path host, so that reports come back to the platform.</summary>
    public static IReadOnlyList<SenderDnsRequirement> ForAlignedRelay(string domain, string label, string? bounceHost,
        string? spfInclude) =>
    [
        new(SenderDnsRequirementKind.ReturnPathMx, label + "." + domain, true, Host: bounceHost),
        new(SenderDnsRequirementKind.Spf, label + "." + domain, false, spfInclude),
        new(SenderDnsRequirementKind.Dmarc, "_dmarc." + domain, false)
    ];

    /// <summary>Direct delivery sends from the return-path host of the domain, so that SPF aligns and reports come
    /// back to the platform; all three are required (002-FR-041). DKIM is required as for every transport.</summary>
    public static IReadOnlyList<SenderDnsRequirement> ForDirect(string domain, string label, string? bounceHost,
        string? spfInclude) =>
    [
        new(SenderDnsRequirementKind.ReturnPathMx, label + "." + domain, true, Host: bounceHost),
        new(SenderDnsRequirementKind.Spf, label + "." + domain, true, spfInclude),
        new(SenderDnsRequirementKind.Dmarc, "_dmarc." + domain, true)
    ];
}
