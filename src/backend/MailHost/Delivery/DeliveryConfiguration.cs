using System.Net;
using System.Text.RegularExpressions;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.MailHost.Delivery;

/// <summary>The settings of one delivery host. Everything about policy is a platform setting in the portal.</summary>
public sealed record DeliveryOptions(bool Enabled, IReadOnlyList<TransportKind> Kinds, string NodeName,
    IReadOnlyList<IPAddress> LocalAddresses, Uri? EgressCheckUrl, int MaxConcurrency, int Port, bool Lab)
{
    public TimeSpan Drain { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>How many of the attempts at once may be of one organization.</summary>
    public int PerOrganization { get; init; } = 1;

    public static DeliveryOptions Read(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!string.Equals(configuration["MailHost:Role"], nameof(MailHostRole.Delivery), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MailHost:Role must be 'delivery'.");
        var testing = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var lab = configuration.GetValue<bool>("EmailDelivery:LabAllowPrivateDestinations");
        var labPort = configuration.GetValue<int?>("EmailDelivery:LabPort");
        if (!testing && (lab || labPort is not null))
            throw new InvalidOperationException("Lab delivery settings cannot be enabled in production.");
        var enabled = configuration.GetValue<bool>("EmailDelivery:Enabled");
        var port = labPort ?? 25;
        if (!enabled) return new(false, [], "", [], null, 0, port, lab);

        var kinds = Values(configuration, "EmailDelivery:Kinds").Select(x => x.ToLowerInvariant() switch
        {
            "direct" => TransportKind.Direct,
            "platform_relay" => TransportKind.PlatformRelay,
            "tenant_relay" => TransportKind.TenantRelay,
            _ => throw new InvalidOperationException("EmailDelivery:Kinds lists direct, platform_relay or tenant_relay.")
        }).Distinct().ToArray();
        if (kinds.Length == 0) kinds = [TransportKind.Direct];

        var node = configuration["EmailDelivery:NodeName"] ?? Environment.MachineName.ToLowerInvariant();
        if (!Regex.IsMatch(node, "^[a-z0-9][a-z0-9.-]{0,62}$"))
            throw new InvalidOperationException("EmailDelivery:NodeName has lowercase letters, digits, dots and hyphens.");

        // Behind a NAT gateway, as on Kubernetes, a replica has no fixed address of its own: mail leaves from
        // whichever it has, and the gateway must translate all of them to the one public sending address.
        var translated = configuration.GetValue<bool>("EmailDelivery:TranslatedEgress");
        var addresses = Values(configuration, "EmailDelivery:LocalAddresses").Select(Address).Distinct().ToArray();
        if (translated && addresses.Length > 0)
            throw new InvalidOperationException(
                "EmailDelivery:TranslatedEgress and EmailDelivery:LocalAddresses exclude each other.");
        if (translated) addresses = [IPAddress.Any];
        if (kinds.Contains(TransportKind.Direct) && addresses.Length == 0)
            throw new InvalidOperationException(
                "Direct delivery requires EmailDelivery:LocalAddresses or EmailDelivery:TranslatedEgress.");

        Uri? egress = null;
        if (configuration["EmailDelivery:EgressCheckUrl"] is { Length: > 0 } url &&
            (!Uri.TryCreate(url, UriKind.Absolute, out egress) ||
                egress.Scheme != Uri.UriSchemeHttps && !(testing && egress.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("EmailDelivery:EgressCheckUrl must be an https URL.");
        // Only the echo service shows which public address the gateway gives to mail.
        if (translated && egress is null && kinds.Contains(TransportKind.Direct))
            throw new InvalidOperationException("EmailDelivery:TranslatedEgress requires EmailDelivery:EgressCheckUrl.");

        var concurrency = configuration.GetValue("EmailDelivery:MaxConcurrency", 4);
        if (concurrency is < 1 or > 32 || port is < 1 or > 65535)
            throw new InvalidOperationException("EmailDelivery:MaxConcurrency is between 1 and 32.");
        // By default one worker is left to the others when a single organization's relay is slow.
        var share = configuration.GetValue("EmailDelivery:PerOrganizationConcurrency", Math.Max(1, concurrency - 1));
        if (share < 1 || share > concurrency)
            throw new InvalidOperationException(
                "EmailDelivery:PerOrganizationConcurrency is between 1 and EmailDelivery:MaxConcurrency.");
        var drain = configuration.GetValue("EmailDelivery:DrainSeconds", 120);
        if (drain is < 1 or > 600)
            throw new InvalidOperationException("EmailDelivery:DrainSeconds is between 1 and 600.");
        return new(true, kinds, node, addresses, egress, concurrency, port, lab)
            { Drain = TimeSpan.FromSeconds(drain), PerOrganization = share };
    }

    // "a,b" or a list.
    private static string[] Values(IConfiguration configuration, string key)
    {
        var section = configuration.GetSection(key);
        var values = section.Value is { } text ? [text] : section.GetChildren().Select(x => x.Value ?? "");
        return values.SelectMany(x => x.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
    }

    private static IPAddress Address(string value)
    {
        if (!IPAddress.TryParse(value, out var address))
            throw new InvalidOperationException("EmailDelivery:LocalAddresses lists IP addresses.");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast) ||
            address.IsIPv6Multicast)
            throw new InvalidOperationException("EmailDelivery:LocalAddresses lists addresses of one interface each.");
        return address;
    }
}
