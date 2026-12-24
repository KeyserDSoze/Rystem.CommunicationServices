using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <summary>Ok has at least one answer, NoData means the name exists without the type, NxDomain that it does not exist.
/// Unavailable is a temporary failure and never means absence.</summary>
public enum DnsLookupStatus { Ok, NoData, NxDomain, Unavailable }

/// <summary>TXT strings are concatenated; names have no trailing dot; the preference belongs to MX.</summary>
public sealed record DnsAnswer(string Value, int Ttl, int? Preference = null);

/// <param name="CanonicalName">The final owner after following CNAMEs.</param>
/// <param name="Authenticated">The trusted validating resolver set AD on every response used.</param>
public sealed record DnsLookupResult(DnsLookupStatus Status, IReadOnlyList<DnsAnswer> Answers,
    string CanonicalName, bool Authenticated);

/// <summary>The one DNS lookup port, over the operator's resolver (005-FR-038).</summary>
public interface IDnsLookup
{
    Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct);
}

public static class ReverseDnsName
{
    /// <summary>The name to ask PTR records of.</summary>
    public static string For(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        Array.Reverse(bytes);
        return address.AddressFamily == AddressFamily.InterNetwork
            ? string.Join('.', bytes) + ".in-addr.arpa"
            : string.Join('.', bytes.SelectMany(b => new[] { (b & 15).ToString("x"), (b >> 4).ToString("x") })) + ".ip6.arpa";
    }
}
