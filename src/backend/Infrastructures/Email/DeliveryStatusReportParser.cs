using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Strict bounded subset of RFC 3464 message/delivery-status BODY only.
/// Parsing proves syntax, not the origin or authenticity of the report.</summary>
public sealed class DeliveryStatusReportParser : IDeliveryStatusReportParser
{
    public const int MaximumReportBytes=32*1024;
    private const int MaximumLineBytes=998;
    private const int MaximumFieldsPerGroup=32;

    public DeliveryStatusReport? Parse(ReadOnlyMemory<byte> machineReport)
    {
        if(machineReport.Length is <1 or >MaximumReportBytes) return null;
        var bytes=machineReport.Span;
        if(bytes.Length<2 || bytes[^2]!=13 || bytes[^1]!=10) return null;
        for(var i=0;i<bytes.Length;i++)
        {
            var b=bytes[i];
            if(b==13)
            {
                if(i+1>=bytes.Length || bytes[++i]!=10) return null;
            }
            else if(b!=9 && (b<32 || b>126)) return null;
        }
        var groups=Encoding.ASCII.GetString(bytes).TrimEnd('\r','\n').Split("\r\n\r\n",StringSplitOptions.None);
        if(groups.Length is <2 or >21) return null;
        var message=ParseGroup(groups[0]);
        if(message is null || !message.TryGetValue("Reporting-MTA",out var mta) || !IsReportingMta(mta) ||
            message.ContainsKey("Final-Recipient") || message.ContainsKey("Original-Recipient") ||
            message.ContainsKey("Action") || message.ContainsKey("Status")) return null;
        message.TryGetValue("Original-Envelope-Id",out var envelopeId);
        if(envelopeId is {Length:>100}) return null;
        var result=new List<DsnRecipient>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        for(var i=1;i<groups.Length;i++)
        {
            var fields=ParseGroup(groups[i]);
            if(fields is null || fields.ContainsKey("Reporting-MTA") || fields.ContainsKey("Original-Envelope-Id") ||
                !fields.TryGetValue("Final-Recipient",out var final) || ParseAddress(final) is not { } address ||
                !fields.TryGetValue("Action",out var actionText) ||
                !fields.TryGetValue("Status",out var status) || !IsStatus(status) ||
                !seen.Add(address)) return null;
            if(fields.TryGetValue("Original-Recipient",out var original) &&
                !string.Equals(ParseAddress(original),address,StringComparison.Ordinal)) return null;
            DsnAction? action=actionText.ToLowerInvariant() switch
            {
                "failed" when status[0] is '4' or '5'=>DsnAction.Failed,
                "delayed" when status[0]=='4'=>DsnAction.Delayed,
                "delivered" when status[0]=='2'=>DsnAction.Delivered,
                "relayed" when status[0]=='2'=>DsnAction.Relayed,
                "expanded" when status[0]=='2'=>DsnAction.Expanded,
                _=>null
            };
            if(action is null) return null;
            result.Add(new(address,action.Value,status));
        }
        return new(envelopeId,result.AsReadOnly());
    }

    private static Dictionary<string,string>? ParseGroup(string group)
    {
        var lines=group.Split("\r\n",StringSplitOptions.None);
        if(lines.Length is <1 or >MaximumFieldsPerGroup) return null;
        var fields=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var line in lines)
        {
            // Deliberately reject folding and duplicate fields, even in diagnostics.
            var colon=line.IndexOf(':');
            if(line.Length>MaximumLineBytes || colon is <1 or >64) return null;
            var name=line[..colon];
            if(!char.IsAsciiLetter(name[0]) || name.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-')) return null;
            var value=line[(colon+1)..].Trim(' ','\t');
            if(value.Length==0 || !fields.TryAdd(name,value)) return null;
        }
        return fields;
    }

    private static bool IsReportingMta(string value)
    {
        var separator=value.IndexOf(';');
        return separator>0 && value[..separator].Trim().Equals("dns",StringComparison.OrdinalIgnoreCase) &&
            value[(separator+1)..].Trim() is {Length:>0 and <=253} host &&
            host.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
    }

    private static string? ParseAddress(string value)
    {
        var separator=value.IndexOf(';');
        if(separator<=0 || !value[..separator].Trim().Equals("rfc822",StringComparison.OrdinalIgnoreCase)) return null;
        var address=value[(separator+1)..].Trim(' ','\t');
        return SenderAddress.Normalize(address);
    }

    private static bool IsStatus(string status)
    {
        var parts=status.Split('.');
        return parts.Length==3 && parts[0] is "2" or "4" or "5" &&
            parts.Skip(1).All(p=>p.Length is >=1 and <=3 && p.All(char.IsAsciiDigit) &&
                (p.Length==1 || p[0]!='0'));
    }
}
