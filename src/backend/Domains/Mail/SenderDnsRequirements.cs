using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>What sending needs in the sender's domain. Only a relay keeping the From address as envelope sender
/// exists today; feature 002 phase 7 adds the return-path host and direct delivery here.</summary>
public enum SenderDnsRequirementKind { Spf, Dmarc }

public sealed record SenderDnsRequirement(SenderDnsRequirementKind Kind, string Name, bool Required, string? SpfInclude = null);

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
}
