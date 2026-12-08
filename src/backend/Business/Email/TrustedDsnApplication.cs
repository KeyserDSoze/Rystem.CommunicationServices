using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public enum DsnAction { Failed, Delayed, Delivered, Relayed, Expanded }

public sealed record DsnRecipient([property:JsonIgnore] string Address,DsnAction Action,string Status)
{
    public override string ToString() => "DsnRecipient [redacted]";
}

public sealed record DeliveryStatusReport([property:JsonIgnore] string? OriginalEnvelopeId,
    [property:JsonIgnore] IReadOnlyList<DsnRecipient> Recipients)
{
    public override string ToString() => "DeliveryStatusReport [redacted]";
}

public interface IDeliveryStatusReportParser
{
    DeliveryStatusReport? Parse(ReadOnlyMemory<byte> machineReport);
}

// INTERNAL TRUST BOUNDARY: only a provenance-verified relay adapter may construct this
// from independently correlated submission/recipient evidence. Never bind it from a DSN,
// SMTP sender, public HTTP input, Message-ID or unauthenticated queue ID.
public sealed record TrustedDsnCorrelation(Guid TenantId,Guid MessageId,
    [property:JsonIgnore] IReadOnlyCollection<string> OriginalRecipients,
    [property:JsonIgnore] string? OriginalEnvelopeId=null)
{
    public override string ToString() => "TrustedDsnCorrelation [redacted]";
}

public sealed record DsnApplyResult(bool Valid,int Recorded=0,int Unchanged=0,int Held=0,int Denied=0,int Ignored=0);

public sealed class TrustedDsnApplication(IDeliveryStatusReportParser parser,RecipientBounceService bounces)
{
    public async Task<DsnApplyResult> ApplyAsync(TrustedDsnCorrelation correlation,ReadOnlyMemory<byte> machineReport,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(correlation is null || correlation.TenantId==Guid.Empty || correlation.MessageId==Guid.Empty ||
            correlation.OriginalRecipients is not {Count:>=1 and <=20}) return new(false);
        var expected=new HashSet<string>(StringComparer.Ordinal);
        foreach(var address in correlation.OriginalRecipients)
            if(SenderAddress.Normalize(address) is not { } normalized ||
                !string.Equals(address,normalized,StringComparison.Ordinal) || !expected.Add(address)) return new(false);

        var report=parser.Parse(machineReport);
        if(report is null || report.Recipients.Count is <1 or >20 ||
            report.OriginalEnvelopeId is not null &&
            !string.Equals(report.OriginalEnvelopeId,correlation.OriginalEnvelopeId,StringComparison.Ordinal))
            return new(false);

        // Validate ALL recipients before the first write, including ignored outcomes.
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in report.Recipients)
            if(!expected.Contains(item.Address) || !seen.Add(item.Address)) return new(false);

        var recorded=0; var unchanged=0; var held=0; var denied=0; var ignored=0;
        foreach(var item in report.Recipients)
        {
            ct.ThrowIfCancellationRequested();
            RecipientBounceKind? kind=item.Action switch
            {
                DsnAction.Failed when item.Status=="5.1.1"=>RecipientBounceKind.Hard,
                DsnAction.Delayed when item.Status.StartsWith("4.",StringComparison.Ordinal)=>RecipientBounceKind.Temporary,
                _=>null
            };
            if(kind is null) { ignored++; continue; }
            switch(await bounces.RecordAsync(correlation.TenantId,correlation.MessageId,item.Address,kind.Value,ct))
            {
                case BounceRecordStatus.Recorded: recorded++; break;
                case BounceRecordStatus.Unchanged: unchanged++; break;
                case BounceRecordStatus.RecordedWithTenantHold: held++; break;
                default: denied++; break;
            }
        }
        // Per-recipient durable writes are monotonic, not an all-or-nothing transaction.
        // Denied is NOT proof of successful consumption (e.g. early feedback or expired payload).
        return new(true,recorded,unchanged,held,denied,ignored);
    }
}
