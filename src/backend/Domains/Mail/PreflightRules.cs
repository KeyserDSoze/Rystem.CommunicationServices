using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>The seven checks of a sending address (002-FR-047). The numbers are stored.</summary>
public enum PreflightCheck { OutboundPort, EgressAddress, ReverseDns, Blocklist, BounceHost, Spf, Keys }
public enum PreflightOutcome { Passed, Failed, Inconclusive }

/// <param name="Code">A fixed code, never text from a peer.</param>
public sealed record PreflightResult(PreflightCheck Check, PreflightOutcome Outcome, string Code);

public enum BlocklistLookup { Found, NotFound, Unavailable }

public static class PreflightRules
{
    /// <summary>Anything missing, failed or inconclusive keeps the address unused.</summary>
    public static bool Passed(IReadOnlyCollection<PreflightResult> results) =>
        results.All(x => x.Outcome == PreflightOutcome.Passed) &&
        Enum.GetValues<PreflightCheck>().All(check => results.Any(x => x.Check == check));

    public static string BlocklistName(IPAddress address, string zone)
    {
        var bytes = address.GetAddressBytes();
        Array.Reverse(bytes);
        var reversed = address.AddressFamily == AddressFamily.InterNetwork
            ? string.Join('.', bytes)
            : string.Join('.', bytes.SelectMany(b => new[] { (b & 15).ToString("x"), (b >> 4).ToString("x") }));
        return reversed + "." + zone;
    }

    /// <summary>A listing is an answer in 127.0.0.0/8, except the 127.255.255.x with which a query is refused.</summary>
    public static (PreflightOutcome, string) Blocklist(BlocklistLookup lookup, IReadOnlyList<string> answers) => lookup switch
    {
        BlocklistLookup.NotFound => (PreflightOutcome.Passed, "not_listed"),
        BlocklistLookup.Found when answers.Any(x => x.StartsWith("127.", StringComparison.Ordinal) &&
            !x.StartsWith("127.255.255.", StringComparison.Ordinal)) => (PreflightOutcome.Failed, "listed"),
        BlocklistLookup.Found => (PreflightOutcome.Inconclusive, "blocklist_refused"),
        _ => (PreflightOutcome.Inconclusive, "blocklist_unavailable")
    };
}
