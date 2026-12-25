using System.Net;
using System.Net.Sockets;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.MailHost.Delivery;

/// <summary>What the checks need from outside the mail protocol.</summary>
public interface IPreflightEnvironment
{
    /// <returns>The address the outside sees for connections from the local one; null when unknown.</returns>
    Task<IPAddress?> EgressAddressAsync(IPAddress local, CancellationToken ct);
    /// <summary>Whether this host can sign with the key of the sample domain.</summary>
    Task<bool> CanSignAsync(SigningSample sample, CancellationToken ct);
}

/// <summary>The seven checks of a sending address (002-FR-047). Anything that cannot be decided does not pass.</summary>
public sealed class PreflightRunner(IDnsLookup lookup, DirectNetwork network, IPreflightEnvironment environment,
    SocketConnect? connect = null)
{
    private const int MaximumAttempts = 3;
    private static readonly string ProbeToken = Guid.Empty.ToString("N");
    private readonly SocketConnect dial = connect ?? DirectSockets.ConnectAsync;

    public async Task<IReadOnlyList<PreflightResult>> RunAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        var checks = new (PreflightCheck Check, Func<Task<(PreflightOutcome, string)>> Run)[]
        {
            (PreflightCheck.OutboundPort, () => OutboundPortAsync(assignment, ct)),
            (PreflightCheck.EgressAddress, () => EgressAsync(assignment, ct)),
            (PreflightCheck.ReverseDns, () => ReverseDnsAsync(assignment, ct)),
            (PreflightCheck.Blocklist, () => BlocklistsAsync(assignment, ct)),
            (PreflightCheck.BounceHost, () => BounceHostAsync(assignment, ct)),
            (PreflightCheck.Spf, () => SpfAsync(assignment, ct)),
            (PreflightCheck.Keys, () => KeysAsync(assignment, ct))
        };
        var results = new List<PreflightResult>(checks.Length);
        foreach (var (check, run) in checks)
        {
            (PreflightOutcome Outcome, string Code) result;
            try { result = await run(); }
            catch (Exception) when (!ct.IsCancellationRequested) { result = Undecided("check_failed"); }
            results.Add(new(check, result.Outcome, result.Code));
        }
        return results;
    }

    private static (PreflightOutcome, string) Passed(string code) => (PreflightOutcome.Passed, code);
    private static (PreflightOutcome, string) Failed(string code) => (PreflightOutcome.Failed, code);
    private static (PreflightOutcome, string) Undecided(string code) => (PreflightOutcome.Inconclusive, code);

    private async Task<(PreflightOutcome, string)> OutboundPortAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        if (assignment.ProbeDomains.Count == 0) return Undecided("no_probe_domain");
        var unavailable = false;
        var attempted = 0;
        foreach (var domain in assignment.ProbeDomains)
        {
            var mx = await lookup.LookupAsync(domain, DnsRecordType.Mx, ct);
            unavailable |= mx.Status == DnsLookupStatus.Unavailable;
            var hosts = mx.Status == DnsLookupStatus.Ok ? mx.Answers.OrderBy(x => x.Preference).Select(x => x.Value).Take(2)
                : mx.Status == DnsLookupStatus.NoData ? [domain] : [];
            foreach (var host in hosts)
            {
                var (addresses, failed) = await AddressesAsync(host, assignment, false, ct);
                unavailable |= failed;
                foreach (var address in addresses)
                {
                    if (attempted++ == MaximumAttempts) return Failed("port_blocked");
                    if (await TalkAsync(assignment, address, (_, _) => Task.FromResult(true), ct) == true)
                        return Passed("greeted");
                }
            }
        }
        return attempted == 0 && unavailable ? Undecided("dns_unavailable") : Failed("port_blocked");
    }

    private async Task<(PreflightOutcome, string)> EgressAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        if (!network.AllowPrivate && !PublicAddressPolicy.IsPublic(assignment.PublicAddress)) return Failed("not_public");
        IPAddress? seen;
        try { seen = await environment.EgressAddressAsync(assignment.LocalAddress, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { seen = null; }
        if (seen is null) return Undecided("egress_unknown");
        if (!seen.Equals(assignment.PublicAddress)) return Failed("egress_differs");
        return assignment.StaticConfirmed ? Passed("address_confirmed") : Failed("static_not_confirmed");
    }

    private async Task<(PreflightOutcome, string)> ReverseDnsAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        var reverse = await lookup.LookupAsync(ReverseDnsName.For(assignment.PublicAddress), DnsRecordType.Ptr, ct);
        if (reverse.Status == DnsLookupStatus.Unavailable) return Undecided("dns_unavailable");
        if (reverse.Status != DnsLookupStatus.Ok) return Failed("ptr_missing");
        if (!reverse.Answers.Any(x => string.Equals(x.Value.TrimEnd('.'), assignment.EhloName, StringComparison.OrdinalIgnoreCase)))
            return Failed("ptr_differs");
        var type = assignment.PublicAddress.AddressFamily == AddressFamily.InterNetwork ? DnsRecordType.A : DnsRecordType.Aaaa;
        var forward = await lookup.LookupAsync(assignment.EhloName, type, ct);
        if (forward.Status == DnsLookupStatus.Unavailable) return Undecided("dns_unavailable");
        return forward.Answers.Any(x => IPAddress.TryParse(x.Value, out var found) && found.Equals(assignment.PublicAddress))
            ? Passed("matches") : Failed("ehlo_differs");
    }

    private async Task<(PreflightOutcome, string)> BlocklistsAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        (PreflightOutcome, string) worst = Passed("not_listed");
        foreach (var zone in assignment.Blocklists)
        {
            var found = await lookup.LookupAsync(PreflightRules.BlocklistName(assignment.PublicAddress, zone), DnsRecordType.A, ct);
            var result = PreflightRules.Blocklist(found.Status switch
            {
                DnsLookupStatus.Ok => BlocklistLookup.Found,
                DnsLookupStatus.Unavailable => BlocklistLookup.Unavailable,
                _ => BlocklistLookup.NotFound
            }, found.Answers.Select(x => x.Value).ToArray());
            if (result.Item1 == PreflightOutcome.Failed) return result;
            if (result.Item1 == PreflightOutcome.Inconclusive) worst = result;
        }
        return worst;
    }

    // What the bounce listener must answer: the empty sender and a recipient of the return-path form (feature 004).
    private async Task<(PreflightOutcome, string)> BounceHostAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(assignment.BounceHost)) return Failed("bounce_host_missing");
        // The listener may run on this very machine, so its own public addresses are not refused here.
        var (addresses, unavailable) = await AddressesAsync(assignment.BounceHost, assignment, true, ct);
        if (unavailable) return Undecided("dns_unavailable");
        var recipient = $"b+{ProbeToken}@{assignment.ReturnPathLabel}.{assignment.BounceHost}";
        foreach (var address in addresses.Take(MaximumAttempts))
        {
            var accepted = await TalkAsync(assignment, address, async (talk, deadline) =>
            {
                var accepted = await talk.CommandAsync("EHLO " + assignment.EhloName, deadline) == 250 &&
                    await talk.CommandAsync("MAIL FROM:<>", deadline) == 250 &&
                    await talk.CommandAsync($"RCPT TO:<{recipient}>", deadline) is >= 200 and < 300;
                await talk.CommandAsync("RSET", deadline);
                return accepted;
            }, ct);
            if (accepted is { } answer) return answer ? Passed("accepted") : Failed("bounce_refused");
        }
        return Failed("bounce_unreachable");
    }

    private async Task<(PreflightOutcome, string)> SpfAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(assignment.SpfInclude)) return Failed("spf_include_missing");
        var verdict = await SpfAuthorization.EvaluateAsync(assignment.SpfInclude, assignment.PublicAddress,
            async (name, type, token) =>
            {
                var found = await lookup.LookupAsync(name, type, token);
                return found.Status == DnsLookupStatus.Unavailable ? null : found.Answers.Select(x => x.Value).ToArray();
            }, ct);
        return verdict switch
        {
            SpfVerdict.Pass => Passed("authorized"),
            SpfVerdict.None => Failed("no_spf_record"),
            SpfVerdict.Fail => Failed("not_authorized"),
            SpfVerdict.TemporaryError => Undecided("dns_unavailable"),
            _ => Failed("spf_invalid")
        };
    }

    private async Task<(PreflightOutcome, string)> KeysAsync(PreflightAssignment assignment, CancellationToken ct)
    {
        if (assignment.Signing is not { } sample) return Passed("no_key_yet");
        try { return await environment.CanSignAsync(sample, ct) ? Passed("signed") : Failed("cannot_sign"); }
        catch (Exception) when (!ct.IsCancellationRequested) { return Failed("cannot_sign"); }
    }

    private async Task<(IReadOnlyList<IPAddress> Addresses, bool Unavailable)> AddressesAsync(string host,
        PreflightAssignment assignment, bool ownAllowed, CancellationToken ct)
    {
        var family = assignment.LocalAddress.AddressFamily;
        var found = await lookup.LookupAsync(host, family == AddressFamily.InterNetwork ? DnsRecordType.A : DnsRecordType.Aaaa, ct);
        var addresses = found.Status != DnsLookupStatus.Ok ? [] : found.Answers
            .Select(x => IPAddress.TryParse(x.Value, out var address) ? address : null)
            .OfType<IPAddress>()
            .Where(x => x.AddressFamily == family && (network.AllowPrivate || PublicAddressPolicy.IsPublic(x) &&
                (ownAllowed || !network.OwnAddresses.Contains(x) && !x.Equals(assignment.PublicAddress))))
            .ToArray();
        return (addresses, found.Status == DnsLookupStatus.Unavailable);
    }

    /// <returns>Null when the host did not answer with a greeting, otherwise the answer of the conversation.</returns>
    private async Task<bool?> TalkAsync(PreflightAssignment assignment, IPAddress address,
        Func<SmtpTalk, CancellationToken, Task<bool>> conversation, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(network.Timeouts.Connect);
        try
        {
            using var socket = await dial(assignment.LocalAddress, new IPEndPoint(address, network.Port), deadline.Token);
            await using var stream = new NetworkStream(socket);
            var talk = new SmtpTalk(stream);
            if (await talk.ReplyAsync(deadline.Token) != 220) return null;
            var answer = await conversation(talk, deadline.Token);
            await talk.CommandAsync("QUIT", deadline.Token);
            return answer;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or SocketException or OperationCanceledException)
        {
            return null;
        }
    }

    // A few plain commands with bounded replies; nothing of a reply but its code is used.
    private sealed class SmtpTalk(Stream stream)
    {
        private const int MaximumBytes = 16 * 1024;
        private readonly byte[] buffer = new byte[1024];
        private int length, position, total;

        public async Task<int> CommandAsync(string command, CancellationToken ct)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"), ct);
            return await ReplyAsync(ct);
        }

        /// <returns>The code of a complete reply; 0 when it is not SMTP or too long.</returns>
        public async Task<int> ReplyAsync(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (total < MaximumBytes)
            {
                if (position == length)
                {
                    position = 0;
                    length = await stream.ReadAsync(buffer, ct);
                    if (length == 0) throw new IOException("Connection closed.");
                }
                var value = (char)buffer[position++];
                total++;
                if (value != '\n')
                {
                    line.Append(value);
                    continue;
                }
                var text = line.ToString().TrimEnd('\r');
                line.Clear();
                if (text.Length < 3 || !int.TryParse(text.AsSpan(0, 3), out var code)) return 0;
                if (text.Length == 3 || text[3] != '-') return code;
            }
            return 0;
        }
    }
}
