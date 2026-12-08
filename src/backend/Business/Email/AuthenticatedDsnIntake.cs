using System.Text.Json.Serialization;

namespace Rystem.CommunicationServices.Business.Email;

// Produced only by the configured attestation verifier. This authenticates the collector's
// assertion, not remote SMTP evidence independently of that collector.
public sealed record AuthenticatedRelayReport([property:JsonIgnore] RelayOutcomeEvidence Evidence,
    [property:JsonIgnore] ReadOnlyMemory<byte> Wire)
{
    public override string ToString()=>"AuthenticatedRelayReport [redacted]";
}

public interface IRelayAttestationVerifier
{
    AuthenticatedRelayReport? Verify(ReadOnlyMemory<byte> packet);
}

public sealed class AuthenticatedDsnIntake(IRelayAttestationVerifier verifier,CorrelatedDsnIntake intake)
{
    public async Task<DsnIntakeResult> ApplyAsync(ReadOnlyMemory<byte> packet,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var report=verifier.Verify(packet);
        if(report is null) return new(DsnIntakeStatus.Rejected);
        return await intake.ApplyAsync(report.Evidence,report.Wire,ct);
    }
}
