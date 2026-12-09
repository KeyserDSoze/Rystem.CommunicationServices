using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Strict ASCII/CRLF multipart/report subset. Never interprets returned mail or human text.</summary>
public sealed class DsnMimeExtractor : IDsnMimeExtractor
{
    public const int MaximumWireBytes=128*1024;
    private const int MaximumHeaderBytes=16*1024;

    public byte[]? ExtractMachineReport(ReadOnlyMemory<byte> wire)
    {
        if(wire.Length is <1 or >MaximumWireBytes) return null;
        var span=wire.Span;
        if(span.Length<2 || span[^2]!=13 || span[^1]!=10) return null;
        var lineLength=0;
        for(var i=0;i<span.Length;i++)
        {
            var b=span[i];
            if(b==13)
            {
                if(i+1>=span.Length || span[++i]!=10 || lineLength>998) return null;
                lineLength=0;
            }
            else
            {
                if(b!=9 && (b<32 || b>126)) return null;
                lineLength++;
            }
        }
        var text=Encoding.ASCII.GetString(span);
        if(!SplitEntity(text,out var top,out var body) ||
            !top.TryGetValue("Content-Type",out var rawType) ||
            !ContentType.TryParse(rawType,out var type) || !type.IsMimeType("multipart","report") ||
            !string.Equals(type.Parameters["report-type"],"delivery-status",StringComparison.OrdinalIgnoreCase) ||
            type.Boundary is not {Length:>=1 and <=70} boundary ||
            !boundary.All(c=>char.IsAsciiLetterOrDigit(c) || "'()+_,-./:=?".Contains(c)) ||
            !IsAsciiMultipartEncoding(top)) return null;

        var marker="--"+boundary;
        var parts=new List<string>();
        StringBuilder? current=null;
        var closed=false;
        foreach(var line in body.Split("\r\n",StringSplitOptions.None))
        {
            if(line==marker || line==marker+"--")
            {
                if(closed) return null;
                if(current is not null)
                {
                    parts.Add(current.ToString());
                    if(parts.Count>3) return null;
                }
                if(line==marker+"--")
                {
                    if(current is null) return null;
                    closed=true;
                    current=null;
                }
                else current=new StringBuilder();
            }
            else if(current is not null) current.Append(line).Append("\r\n");
            else if(closed && !string.IsNullOrWhiteSpace(line)) return null;
        }
        if(!closed || parts.Count is <2 or >3) return null;
        string? machine=null;
        for(var index=0;index<parts.Count;index++)
        {
            if(!SplitEntity(parts[index],out var fields,out var content) ||
                !fields.TryGetValue("Content-Type",out var value) ||
                !ContentType.TryParse(value,out var part)) return null;
            if(index==0)
            {
                if(!part.IsMimeType("text","plain")) return null;
            }
            else if(index==1)
            {
                if(!part.IsMimeType("message","delivery-status") || !IsSevenBit(fields)) return null;
                machine=content;
            }
            else if(!part.IsMimeType("message","rfc822") && !part.IsMimeType("text","rfc822-headers")) return null;
        }
        if(machine is null || machine.Length is <1 or >DeliveryStatusReportParser.MaximumReportBytes) return null;
        // Preserve the original machine part bytes; do not normalize malformed status fields.
        return Encoding.ASCII.GetBytes(machine);
    }

    // Postfix can label the outer multipart/report 8bit based on the original
    // envelope encoding, even when every actual byte is ASCII. Both 7bit and
    // 8bit are identity encodings; the complete wire has already passed the
    // strict ASCII/CRLF and size checks. Never decode an outer transfer encoding.
    // The authoritative machine part still requires explicit/default 7bit.
    private static bool IsAsciiMultipartEncoding(Dictionary<string,string> fields) =>
        IsSevenBit(fields) ||
        fields.TryGetValue("Content-Transfer-Encoding",out var encoding) &&
        string.Equals(encoding,"8bit",StringComparison.OrdinalIgnoreCase);

    private static bool IsSevenBit(Dictionary<string,string> fields) =>
        !fields.TryGetValue("Content-Transfer-Encoding",out var encoding) ||
        string.Equals(encoding,"7bit",StringComparison.OrdinalIgnoreCase);

    private static bool SplitEntity(string text,out Dictionary<string,string> headers,out string body)
    {
        headers=new(StringComparer.OrdinalIgnoreCase);
        body=string.Empty;
        var separator=text.IndexOf("\r\n\r\n",StringComparison.Ordinal);
        if(separator is <1 or >MaximumHeaderBytes) return false;
        string? previous=null;
        foreach(var line in text[..separator].Split("\r\n",StringSplitOptions.None))
        {
            if(line.StartsWith(' ') || line.StartsWith('\t'))
            {
                if(previous is null) return false;
                headers[previous]+=" "+line.Trim();
                continue;
            }
            var colon=line.IndexOf(':');
            if(colon is <1 or >64) return false;
            var name=line[..colon];
            if(!name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-')) return false;
            var value=line[(colon+1)..].Trim();
            // Trace headers may legitimately repeat; they are never used as evidence.
            if(!headers.TryAdd(name,value))
            {
                if(!name.Equals("Received",StringComparison.OrdinalIgnoreCase)) return false;
                headers[name]=value;
            }
            previous=name;
        }
        body=text[(separator+4)..];
        return true;
    }
}
