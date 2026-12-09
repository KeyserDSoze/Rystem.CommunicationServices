using System.Text;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

// Capturer must obtain these independently from relay-owned records, NOT from DSN headers.
// Generation is a capture-owned identifier for one original submission in one relay instance;
// a reused queue ID or recaptured unrelated file must never get the same generation.
public sealed record PostfixRecordIdentity([property:JsonIgnore] string Instance,
    [property:JsonIgnore] string QueueId,[property:JsonIgnore] Guid Generation)
{
    public override string ToString()=>"PostfixRecordIdentity [redacted]";
}

public enum PostfixOutcomeLog { Bounce, Defer }

public sealed class PostfixSnapshotEvidence
{
    private const int MaximumSnapshotBytes=64*1024;
    private const int MaximumLines=512;
    private readonly string returnPath;

    public PostfixSnapshotEvidence(string returnPath)
    {
        if(string.IsNullOrEmpty(returnPath) ||
            !string.Equals(SenderAddress.Normalize(returnPath),returnPath,StringComparison.Ordinal))
            throw new ArgumentException("Canonical collector return path required.");
        this.returnPath=returnPath;
    }

    // Only for capture from an isolated outbound relay where authenticated submission,
    // queue generation and local authoritative outcome provenance have already been verified.
    // The parser cannot prove file ownership, queue generation or remote recipient existence.
    // No path lookup, filesystem privilege, arbitrary mail or report-derived evidence here.
    public RelayOutcomeEvidence? Derive(PostfixRecordIdentity envelopeIdentity,ReadOnlyMemory<byte> envelope,
        PostfixRecordIdentity logIdentity,PostfixOutcomeLog kind,ReadOnlyMemory<byte> log)
    {
        if(!ValidIdentity(envelopeIdentity) || envelopeIdentity!=logIdentity ||
            !Enum.IsDefined(kind)) return null;
        var lines=Lines(envelope);
        var outcomes=Lines(log);
        if(lines is null || outcomes is null) return null;
        var original=ParseEnvelope(envelopeIdentity.QueueId,lines);
        if(original is null) return null;
        var recipients=ParseLog(kind,outcomes,original.Value.Recipients);
        return recipients is null?null:new(original.Value.Token,recipients);
    }

    // Consistency only: the caller must independently verify original submission provenance.
    internal bool MatchesOriginalEnvelope(PostfixRecordIdentity identity,ReadOnlyMemory<byte> envelope,Guid expectedToken)
    {
        if(!ValidIdentity(identity) || expectedToken==Guid.Empty) return false;
        var lines=Lines(envelope);
        return lines is not null && ParseEnvelope(identity.QueueId,lines)?.Token==expectedToken;
    }

    private (Guid Token,HashSet<string> Recipients)? ParseEnvelope(string queueId,string[] lines)
    {
        // Strict postcat -e -q envelope subset. No message-content section accepted.
        var started=false;
        var ended=false;
        var extracted=false;
        var contentMarker=false;
        string? sender=null, pendingOriginal=null;
        Guid token=Guid.Empty;
        var recipients=new HashSet<string>(StringComparer.Ordinal);
        foreach(var line in lines)
        {
            if(line.Length==0) continue;
            if(ended) return null;
            if(line.StartsWith("*** ENVELOPE RECORDS ",StringComparison.Ordinal))
            {
                if(started || !MarkerMatches(line,"*** ENVELOPE RECORDS ",queueId)) return null;
                started=true;
                continue;
            }
            if(!started) return null;
            if(line.StartsWith("*** MESSAGE FILE END ",StringComparison.Ordinal))
            {
                if(!MarkerMatches(line,"*** MESSAGE FILE END ",queueId) || pendingOriginal is not null) return null;
                ended=true;
                continue;
            }
            // postcat -e can print the boundary marker without any message text.
            if(line.StartsWith("*** MESSAGE CONTENTS ",StringComparison.Ordinal))
            {
                if(contentMarker || extracted || !MarkerMatches(line,"*** MESSAGE CONTENTS ",queueId) ||
                    pendingOriginal is not null) return null;
                contentMarker=true;
                continue;
            }
            if(line.StartsWith("*** HEADER EXTRACTED ",StringComparison.Ordinal))
            {
                if(extracted || !MarkerMatches(line,"*** HEADER EXTRACTED ",queueId) || pendingOriginal is not null) return null;
                extracted=true;
                continue;
            }
            if(line.StartsWith("***",StringComparison.Ordinal) || contentMarker && !extracted) return null;
            var colon=line.IndexOf(": ",StringComparison.Ordinal);
            if(colon<1) return null;
            var name=line[..colon];
            var value=line[(colon+2)..];
            switch(name)
            {
                case "sender":
                    if(sender is not null || !string.Equals(value,returnPath,StringComparison.Ordinal)) return null;
                    sender=value;
                    break;
                case "named_attribute":
                    if(value.StartsWith("envelope_id=",StringComparison.Ordinal))
                    {
                        var id=value["envelope_id=".Length..];
                        if(token!=Guid.Empty || !Guid.TryParseExact(id,"N",out token) ||
                            token==Guid.Empty || id!=token.ToString("N")) return null;
                    }
                    break;
                case "original_recipient":
                    if(pendingOriginal is not null || !CanonicalAddress(value)) return null;
                    pendingOriginal=value;
                    break;
                case "recipient":
                    if(pendingOriginal is null || pendingOriginal!=value || !recipients.Add(value) ||
                        recipients.Count>20) return null;
                    pendingOriginal=null;
                    break;
                // Remaining queue metadata is not evidence. Disallow message content.
                case "message_size": case "message_arrival_time": case "create_time": case "queue_file_create_time":
                case "content_filter": case "warning_message_time": case "message_flags":
                case "message_encoding":
                    break;
                default: return null;
            }
        }
        if(!started || !ended || !extracted || sender is null || token==Guid.Empty || recipients.Count==0) return null;
        return (token,recipients);
    }

    private static IReadOnlyList<DsnRecipient>? ParseLog(PostfixOutcomeLog kind,string[] lines,HashSet<string> original)
    {
        var records=new List<DsnRecipient>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        bool Finish()
        {
            if(fields.Count==0) return true;
            if(!fields.TryGetValue("recipient",out var address) || !original.Contains(address) ||
                !fields.TryGetValue("status",out var status) || !ValidStatus(status) ||
                !fields.TryGetValue("action",out var action) ||
                !seen.Add(address) || records.Count>=20) return false;
            // Postfix omits original_recipient when it compares equal ignoring case.
            // Never infer exact identity from that omission: the independently captured
            // envelope must contain the unchanged pair (checked above), and the log
            // must supply at least one exact original-recipient field. If both are
            // present they must both agree, even for local-part case differences.
            var hasOriginal=fields.TryGetValue("original_recipient",out var before);
            var hasDsnOriginal=fields.TryGetValue("dsn_orig_rcpt",out var dsnOriginal);
            if(!hasOriginal && !hasDsnOriginal ||
                hasOriginal && before!=address ||
                hasDsnOriginal && dsnOriginal!="rfc822;"+address && dsnOriginal!="rfc822; "+address)
                return false;
            var outcome=kind switch
            {
                PostfixOutcomeLog.Bounce when action=="failed" && status[0]=='5'=>DsnAction.Failed,
                PostfixOutcomeLog.Defer when action=="delayed" && status[0]=='4'=>DsnAction.Delayed,
                _=>(DsnAction?)null
            };
            if(outcome is null) return false;
            records.Add(new(address,outcome.Value,status));
            fields.Clear();
            return true;
        }
        foreach(var line in lines)
        {
            if(line.Length==0)
            {
                if(!Finish()) return null;
                continue;
            }
            // bounce_append_service writes exact name=value lines. Split only at
            // the first delimiter; diagnostic text is never interpreted as fields.
            var equals=line.IndexOf('=');
            if(equals<1 || fields.Count>=16) return null;
            var name=line[..equals];
            if(name is not ("recipient" or "original_recipient" or "dsn_orig_rcpt" or "offset" or
                "notify_flags" or "status" or "action" or "diag_type" or "diag_text" or
                "mta_type" or "mta_mname" or "reason")) return null;
            if(!fields.TryAdd(name,line[(equals+1)..])) return null;
        }
        if(!Finish() || records.Count==0) return null;
        return records.AsReadOnly();
    }

    private static bool ValidStatus(string status)
    {
        var parts=status.Split('.');
        return parts.Length==3 && parts[0] is "4" or "5" &&
            parts.Skip(1).All(p=>p.Length is >=1 and <=3 && p.All(char.IsAsciiDigit) &&
                (p.Length==1 || p[0]!='0'));
    }

    private static bool CanonicalAddress(string address)=>
        address.Length is >=1 and <=254 && string.Equals(SenderAddress.Normalize(address),address,StringComparison.Ordinal);

    internal static bool ValidIdentity(PostfixRecordIdentity identity)=>
        identity is not null && identity.Generation!=Guid.Empty &&
        identity.Instance is {Length:>=1 and <=64} &&
        identity.Instance.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        identity.QueueId is {Length:>=5 and <=40} && identity.QueueId.All(char.IsAsciiLetterOrDigit);

    private static bool MarkerMatches(string line,string prefix,string queueId)
    {
        if(line.Length<=prefix.Length+4 || !line.EndsWith(" ***",StringComparison.Ordinal)) return false;
        var path=line[prefix.Length..^4].Split('/');
        return path.Length is 2 or 3 && path[0] is "incoming" or "active" or "deferred" or "hold" &&
            path[^1]==queueId && (path.Length==2 || path[1].Length==1 && char.IsAsciiLetterOrDigit(path[1][0]));
    }

    private static string[]? Lines(ReadOnlyMemory<byte> snapshot)
    {
        if(snapshot.Length is <1 or >MaximumSnapshotBytes || snapshot.Span[^1]!=10) return null;
        foreach(var b in snapshot.Span)
            if(b!=10 && (b<32 || b>126)) return null;
        var lines=Encoding.ASCII.GetString(snapshot.Span).Split('\n',StringSplitOptions.None);
        return lines.Length<=MaximumLines && lines.All(line=>line.Length<=998)?lines:null;
    }

    public override string ToString()=>"PostfixSnapshotEvidence [redacted]";
}
