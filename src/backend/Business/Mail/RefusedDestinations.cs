using System.Net;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>The installation's own public names and addresses, which no webhook may lead to (003-FR-018). A listed
/// name is refused; so is a listed address, and whatever a listed name leads to, so that another name for the same
/// place is refused too.</summary>
public sealed partial class RefusedDestinations
{
    /// <summary>How long where the listed names lead is remembered.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    private readonly HashSet<string> names;
    private readonly IPNetwork[] networks;
    private readonly IHostResolver resolver;
    private readonly TimeProvider clock;
    private volatile Looked? looked;

    private sealed record Looked(long At, HashSet<IPAddress> Addresses);

    private RefusedDestinations(HashSet<string> names, IPNetwork[] networks, IHostResolver resolver, TimeProvider clock) =>
        (this.names, this.networks, this.resolver, this.clock) = (names, networks, resolver, clock);

    /// <param name="text">Names, addresses and ranges (CIDR), separated by commas or spaces.</param>
    public static RefusedDestinations Parse(string? text, IHostResolver resolver, TimeProvider? clock = null)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var networks = new List<IPNetwork>();
        foreach (var entry in (text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(entry, out var address))
                networks.Add(new(Plain(address), Plain(address).GetAddressBytes().Length * 8));
            else if (IPNetwork.TryParse(entry, out var network)) networks.Add(network);
            else if (HostName().IsMatch(entry)) names.Add(entry.TrimEnd('.'));
            else throw new InvalidOperationException("MailEvents:RefusedDestinations takes host names, IP addresses and ranges.");
        }
        return new(names, [.. networks], resolver, clock ?? TimeProvider.System);
    }

    public bool Name(string host) => names.Contains(host.TrimEnd('.'));

    public async Task<bool> AnyAsync(IReadOnlyList<IPAddress> addresses, CancellationToken ct)
    {
        var plain = addresses.Select(Plain).ToArray();
        if (plain.Any(address => networks.Any(network => network.Contains(address)))) return true;
        if (names.Count == 0) return false;
        var current = looked;
        if (current is null || clock.GetElapsedTime(current.At) >= Fresh)
        {
            var found = await Task.WhenAll(names.Select(name => resolver.ResolveAsync(name, ct)));
            looked = current = new(clock.GetTimestamp(), [.. found.SelectMany(x => x).Select(Plain)]);
        }
        return plain.Any(current.Addresses.Contains);
    }

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    [GeneratedRegex(@"^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*\.?\z")]
    private static partial Regex HostName();
}
