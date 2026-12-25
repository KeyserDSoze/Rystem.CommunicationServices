using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Domains.Mail;

public enum SpfVerdict { Pass, Fail, None, TemporaryError, PermanentError, SoftFail, Neutral }

/// <summary>What a receiver knows about the client and the envelope sender (RFC 7208 4.1).</summary>
public sealed record SpfContext(IPAddress Address, string Helo, string Sender, string Domain);

/// <summary>Whether an SPF record authorizes an address, as a receiver would decide it (RFC 7208), for the
/// preflight. What is not evaluated (macros, exists, ptr) is an error, never a pass.</summary>
public static class SpfAuthorization
{
    /// <param name="lookup">The values of a name and type (MX values are host names); null when DNS failed.</param>
    public static Task<SpfVerdict> EvaluateAsync(string domain, IPAddress address,
        Func<string, DnsRecordType, CancellationToken, Task<IReadOnlyList<string>?>> lookup, CancellationToken ct) =>
        new Evaluation(address, lookup, ct).RunAsync(domain);

    /// <summary>The check a receiver makes of an incoming connection, with every result RFC 7208 distinguishes,
    /// macros, "exists" and the void lookup limit. "ptr" is not evaluated: an error, never a pass.</summary>
    public static Task<SpfVerdict> EvaluateReceivedAsync(SpfContext context,
        Func<string, DnsRecordType, CancellationToken, Task<IReadOnlyList<string>?>> lookup, CancellationToken ct) =>
        new Evaluation(context.Address, lookup, ct) { Received = context }.RunAsync(context.Domain.ToLowerInvariant());

    private sealed class Evaluation(IPAddress address,
        Func<string, DnsRecordType, CancellationToken, Task<IReadOnlyList<string>?>> lookup, CancellationToken ct)
    {
        private int lookups, voids;
        public SpfContext? Received { get; init; }

        public async Task<SpfVerdict> RunAsync(string domain)
        {
            if (await lookup(domain, DnsRecordType.Txt, ct) is not { } values) return SpfVerdict.TemporaryError;
            var records = values.Where(SpfRecord.IsSpf).ToArray();
            if (records.Length == 0) return SpfVerdict.None;
            if (records.Length > 1) return SpfVerdict.PermanentError;
            string? redirect = null;
            foreach (var term in records[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                if (term.Contains('%') && Received is null) return SpfVerdict.PermanentError;
                if (term.StartsWith("redirect=", StringComparison.OrdinalIgnoreCase)) { redirect = term[9..]; continue; }
                if (term.Contains('=') && !term.Contains(':')) continue;
                var qualifier = term[0] is '+' or '-' or '~' or '?' ? term[0] : '+';
                var mechanism = term[0] == qualifier && term[0] is '+' or '-' or '~' or '?' ? term[1..] : term;
                var (match, error) = await MatchAsync(domain, mechanism);
                if (error is { } failed) return failed;
                if (match) return qualifier switch
                {
                    '+' => SpfVerdict.Pass,
                    '~' when Received is not null => SpfVerdict.SoftFail,
                    '?' when Received is not null => SpfVerdict.Neutral,
                    _ => SpfVerdict.Fail
                };
            }
            if (redirect is null) return Received is null ? SpfVerdict.Fail : SpfVerdict.Neutral;
            if (!Count() || Expand(redirect, domain) is not { } next) return SpfVerdict.PermanentError;
            var target = await RunAsync(next.ToLowerInvariant());
            return target == SpfVerdict.None ? SpfVerdict.PermanentError : target;
        }

        private bool Count() => ++lookups <= SpfRecord.MaximumLookups;

        private async Task<(bool Match, SpfVerdict? Error)> MatchAsync(string domain, string mechanism)
        {
            var end = mechanism.IndexOfAny([':', '/']);
            var name = (end < 0 ? mechanism : mechanism[..end]).ToLowerInvariant();
            var rest = end < 0 ? "" : mechanism[end..];
            var argument = rest.StartsWith(':') ? rest[1..] : rest;
            if (Received is not null && name is "include" or "a" or "mx" or "exists")
            {
                if (Expand(argument, domain) is not { } expanded) return (false, SpfVerdict.PermanentError);
                argument = expanded;
            }
            switch (name)
            {
                case "exists" when Received is not null:
                    if (argument.Length == 0 || !Count()) return (false, SpfVerdict.PermanentError);
                    if (await lookup(argument.ToLowerInvariant(), DnsRecordType.A, ct) is not { } existing)
                        return (false, SpfVerdict.TemporaryError);
                    return existing.Count > 0 ? (true, null) : (false, Void());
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
                        SpfVerdict.Fail or SpfVerdict.SoftFail or SpfVerdict.Neutral => (false, null),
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
                        if (Received is not null && exchanges.Count == 0 && Void() is { } none) return (false, none);
                        hosts = exchanges.Take(SpfRecord.MaximumLookups).ToArray();
                    }
                    var type = address.AddressFamily == AddressFamily.InterNetwork ? DnsRecordType.A : DnsRecordType.Aaaa;
                    var length = Prefix(prefix, type == DnsRecordType.A);
                    foreach (var target in hosts)
                    {
                        if (await lookup(target, type, ct) is not { } addresses) return (false, SpfVerdict.TemporaryError);
                        if (Received is not null && addresses.Count == 0 && Void() is { } refused) return (false, refused);
                        foreach (var candidate in addresses)
                            if (IPAddress.TryParse(candidate, out var found) && Same(found, length)) return (true, null);
                    }
                    return (false, null);
                default:
                    return (false, SpfVerdict.PermanentError);
            }
        }

        private SpfVerdict? Void() => ++voids > 2 ? SpfVerdict.PermanentError : null;

        // Macros of RFC 7208 section 7; null when the text is not valid.
        private string? Expand(string spec, string domain)
        {
            if (!spec.Contains('%')) return spec;
            var context = Received!;
            var result = new System.Text.StringBuilder();
            for (var i = 0; i < spec.Length; i++)
            {
                if (spec[i] != '%') { result.Append(spec[i]); continue; }
                if (++i >= spec.Length) return null;
                if (spec[i] is '%' or '_' or '-') { result.Append(spec[i] switch { '%' => "%", '_' => " ", _ => "%20" }); continue; }
                var end = spec.IndexOf('}', i);
                if (spec[i] != '{' || end < i + 2) return null;
                var body = spec[(i + 1)..end];
                i = end;
                var at = context.Sender.LastIndexOf('@');
                var local = at > 0 ? context.Sender[..at] : "postmaster";
                var sender = local + "@" + context.Sender[(at + 1)..];
                var value = char.ToLowerInvariant(body[0]) switch
                {
                    's' => sender,
                    'l' => local,
                    'o' => context.Sender[(at + 1)..],
                    'd' => domain,
                    'i' => context.Address.AddressFamily == AddressFamily.InterNetwork ? context.Address.ToString()
                        : string.Join('.', context.Address.GetAddressBytes().SelectMany(b => new[] { (b >> 4).ToString("x"), (b & 15).ToString("x") })),
                    'v' => context.Address.AddressFamily == AddressFamily.InterNetwork ? "in-addr" : "ip6",
                    'h' => context.Helo,
                    'p' => "unknown",
                    _ => null
                };
                if (value is null) return null;
                var rest = body.AsSpan(1);
                var digits = 0;
                while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
                var keep = digits == 0 ? 0 : digits > 3 ? 128 : int.Parse(rest[..digits]);
                if (digits > 0 && keep == 0) return null;
                rest = rest[digits..];
                var reverse = rest.Length > 0 && char.ToLowerInvariant(rest[0]) == 'r';
                if (reverse) rest = rest[1..];
                if (rest.ContainsAnyExcept(".-+,/_=")) return null;
                var parts = value.Split(rest.Length == 0 ? ['.'] : rest.ToArray());
                if (reverse) Array.Reverse(parts);
                if (keep > 0 && parts.Length > keep) parts = parts[^keep..];
                var joined = string.Join('.', parts);
                result.Append(char.IsUpper(body[0]) ? Uri.EscapeDataString(joined) : joined);
                if (result.Length > 4096) return null;
            }
            var expanded = result.ToString();
            while (expanded.Length > 253 && expanded.IndexOf('.') is var dot && dot >= 0) expanded = expanded[(dot + 1)..];
            return expanded;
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
