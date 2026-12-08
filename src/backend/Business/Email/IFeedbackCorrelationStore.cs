using System.Text.Json.Serialization;

namespace Rystem.CommunicationServices.Business.Email;

// Lookup identifies a persisted original envelope, NOT independently authenticated DSN evidence.
// Do not turn this into TrustedDsnCorrelation without verifying source-specific provenance.
public sealed record FeedbackCorrelation(Guid TenantId,Guid MessageId,
    [property:JsonIgnore] IReadOnlyList<string> Recipients)
{
    public override string ToString() => "FeedbackCorrelation [redacted]";
}

public interface IFeedbackCorrelationStore
{
    Task<FeedbackCorrelation?> ResolveAsync(Guid token,CancellationToken ct);
}
