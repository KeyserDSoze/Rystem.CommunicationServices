using System.Net;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <summary>The operator's blocklists, none by default (004-FR-019). A zone that fails or refuses the question
/// lists nobody.</summary>
public sealed class DnsBlockList(IDnsLookup dns, IReadOnlyList<string> zones)
{
    public async Task<bool> IsListedAsync(IPAddress address, CancellationToken ct)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (var zone in zones)
        {
            var found = await dns.LookupAsync(PreflightRules.BlocklistName(address, zone), DnsRecordType.A, ct);
            if (found.Status == DnsLookupStatus.Ok && PreflightRules.Blocklist(BlocklistLookup.Found,
                    found.Answers.Select(x => x.Value).ToArray()).Item1 == PreflightOutcome.Failed) return true;
        }
        return false;
    }
}
