using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Domains.Mail;

public enum SpfVerdict { Pass, Fail, None, TemporaryError, PermanentError }

/// <summary>Whether an SPF record authorizes an address, as a receiver would decide it (RFC 7208), for the
/// preflight. What is not evaluated (macros, exists, ptr) is an error, never a pass.</summary>
public static class SpfAuthorization
{
    /// <param name="lookup">The values of a name and type (MX values are host names); null when DNS failed.</param>
    public static Task<SpfVerdict> EvaluateAsync(string domain, IPAddress address,
        Func<string, DnsRecordType, CancellationToken, Task<IReadOnlyList<string>?>> lookup, CancellationToken ct) =>
        new Evaluation(address, lookup, ct).RunAsync(domain);

    private sealed class Evaluation(IPAddress address,
        Func<string, DnsRecordType, CancellationToken, Task<IReadOnlyList<string>?>> lookup, CancellationToken ct)
    {
        private int lookups;

        public async Task<SpfVerdict> RunAsync(string domain)
        {
            if (await lookup(domain, DnsRecordType.Txt, ct) is not { } values) return SpfVerdict.TemporaryError;
            var records = values.Where(SpfRecord.IsSpf).ToArray();
            if (records.Length == 0) return SpfVerdict.None;
            if (records.Length > 1) return SpfVerdict.PermanentError;
            string? redirect = null;
            foreach (var term in records[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                if (term.Contains('%')) return SpfVerdict.PermanentError;
                if (term.StartsWith("redirect=", StringComparison.OrdinalIgnoreCase)) { redirect = term[9..]; continue; }
                if (term.Contains('=')) continue;
                var qualifier = term[0] is '+' or '-' or '~' or '?' ? term[0] : '+';
                var mechanism = term[0] == qualifier && term[0] is '+' or '-' or '~' or '?' ? term[1..] : term;
                var (match, error) = await MatchAsync(domain, mechanism);
                if (error is { } failed) return failed;
                if (match) return qualifier == '+' ? SpfVerdict.Pass : SpfVerdict.Fail;
            }
            if (redirect is null) return SpfVerdict.Fail;
            if (!Count()) return SpfVerdict.PermanentError;
            var target = await RunAsync(redirect.ToLowerInvariant());
            return target == SpfVerdict.None ? SpfVerdict.PermanentError : target;
        }

        private bool Count() => ++lookups <= SpfRecord.MaximumLookups;

        private async Task<(bool Match, SpfVerdict? Error)> MatchAsync(string domain, string mechanism)
        {
            var end = mechanism.IndexOfAny([':', '/']);
            var name = (end < 0 ? mechanism : mechanism[..end]).ToLowerInvariant();
            var rest = end < 0 ? "" : mechanism[end..];
            var argument = rest.StartsWith(':') ? rest[1..] : rest;
            switch (name)
            {
                case "all":
                    return (true, null);
                case "ip4" or "ip6":
                    return IPNetwork.TryParse(argument.Contains('/') ? argument : argument + (name == "ip4" ? "/32" : "/128"),
                        out var network) ? (network.Contains(address), null) : (Contains(argument), null);
                case "include":
                    if (argument.Length == 0 || !Count()) return (false, SpfVerdict.PermanentError);
                    var included = await RunAsync(argument.ToLowerInvariant());
                    return included switch
                    {
                        SpfVerdict.Pass => (true, null),
                        SpfVerdict.Fail => (false, null),
                        SpfVerdict.TemporaryError => (false, SpfVerdict.TemporaryError),
                        _ => (false, SpfVerdict.PermanentError)
                    };
                case "a" or "mx":
                    if (!Count()) return (false, SpfVerdict.PermanentError);
                    var slash = argument.IndexOf('/');
                    var host = slash < 0 ? argument : argument[..slash];
                    var prefix = slash < 0 ? "" : argument[slash..];
                    if (host.Length == 0) host = domain;
                    IReadOnlyList<string> hosts = [host.ToLowerInvariant()];
                    if (name == "mx")
                    {
                        if (await lookup(hosts[0], DnsRecordType.Mx, ct) is not { } exchanges)
                            return (false, SpfVerdict.TemporaryError);
                        hosts = exchanges.Take(SpfRecord.MaximumLookups).ToArray();
                    }
                    var type = address.AddressFamily == AddressFamily.InterNetwork ? DnsRecordType.A : DnsRecordType.Aaaa;
                    var length = Prefix(prefix, type == DnsRecordType.A);
                    foreach (var target in hosts)
                    {
                        if (await lookup(target, type, ct) is not { } addresses) return (false, SpfVerdict.TemporaryError);
                        foreach (var candidate in addresses)
                            if (IPAddress.TryParse(candidate, out var found) && Same(found, length)) return (true, null);
                    }
                    return (false, null);
                default:
                    return (false, SpfVerdict.PermanentError);
            }
        }

        // A network written with host bits set, such as 198.51.100.7/24.
        private bool Contains(string argument)
        {
            var slash = argument.IndexOf('/');
            return slash > 0 && IPAddress.TryParse(argument[..slash], out var start) &&
                int.TryParse(argument[(slash + 1)..], out var length) && Same(start, length);
        }

        private bool Same(IPAddress other, int length)
        {
            if (other.AddressFamily != address.AddressFamily) return false;
            var left = address.GetAddressBytes();
            var right = other.GetAddressBytes();
            if (length < 0 || length > left.Length * 8) return false;
            for (var bit = 0; bit < length; bit++)
                if (((left[bit / 8] ^ right[bit / 8]) & (0x80 >> (bit % 8))) != 0) return false;
            return true;
        }

        // "/24", "//64" or "/24//64": the length of the family asked for.
        private static int Prefix(string value, bool v4)
        {
            var parts = value.Split("//");
            var text = v4 ? parts[0].TrimStart('/') : parts.Length > 1 ? parts[1] : "";
            return int.TryParse(text, out var length) ? length : v4 ? 32 : 128;
        }
    }
}
