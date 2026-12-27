using System.Diagnostics.Metrics;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.MailHost.Inbound;

/// <summary>What happens to complaint reports (002-FR-052): a counter by answer, and a log line that names at most the
/// signing domains, so that the operator can list a provider whose reports are ignored.</summary>
internal sealed class ComplaintTelemetry(ILogger<ComplaintTelemetry> logger) : IComplaintObserver
{
    private static readonly Meter Meter = new("Rystem.CommunicationServices.MailHost");
    private static readonly Counter<long> Reports = Meter.CreateCounter<long>("rystem.feedback.reports");

    public void Answered(ComplaintAnswer answer, IReadOnlyList<string> signers)
    {
        var result = answer switch
        {
            ComplaintAnswer.Recorded => "recorded", ComplaintAnswer.Repeated => "repeated",
            ComplaintAnswer.NoMatch => "no_match", ComplaintAnswer.NotSigned => "not_signed",
            ComplaintAnswer.NotAddressed => "not_addressed", ComplaintAnswer.Deferred => "deferred", _ => "not_report"
        };
        Reports.Add(1, new KeyValuePair<string, object?>("result", result));
        // Domain names only, already reduced to letters, digits, hyphens and dots.
        logger.LogInformation("Complaint report: {Result}. Signing domains: {Signers}.", result,
            signers.Count == 0 ? "none" : string.Join(", ", signers));
    }
}
