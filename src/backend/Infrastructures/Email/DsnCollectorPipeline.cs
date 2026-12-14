using System.Runtime.Versioning;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Collector-side composition for an independently trusted capture source.
/// Neither the supplied evidence nor matching snapshots prove provenance on their own.
/// Never expose this component as a public report-signing service.
/// The owner schedules cycles and retains source evidence; dispose after all calls complete.</summary>
[SupportedOSPlatform("linux")]
public sealed class DsnCollectorPipeline : IDisposable
{
    private readonly PostfixSnapshotEvidence snapshots;
    private readonly HmacRelayAttestationProducer producer;
    private readonly HmacRelayAttestationVerifier verifier;
    private readonly DsnCollectorSpool spool;
    private readonly DsnLocalDeliveryClient delivery;
    private bool disposed;
    private int deliveryActive;

    public DsnCollectorPipeline(string collectorId,byte[] key,string returnPath,
        string spoolDirectory,string socketDirectory,TimeProvider clock,int capacity=DsnCollectorSpool.MaximumEntries)
    {
        if(!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DSN collector requires Linux.");
        ArgumentNullException.ThrowIfNull(clock);
        if(key is not {Length:32}) throw new ArgumentException("Invalid collector key.");
        if(string.IsNullOrWhiteSpace(spoolDirectory) || !Path.IsPathFullyQualified(spoolDirectory) ||
            string.IsNullOrWhiteSpace(socketDirectory) || !Path.IsPathFullyQualified(socketDirectory))
            throw new ArgumentException("Explicit private collector directories required.");
        var spoolPath=Path.TrimEndingDirectorySeparator(Path.GetFullPath(spoolDirectory));
        var socketPath=Path.TrimEndingDirectorySeparator(Path.GetFullPath(socketDirectory));
        if(string.Equals(spoolPath,socketPath,StringComparison.Ordinal))
            throw new ArgumentException("Separate spool and socket directories required.");
        snapshots=new(returnPath);
        delivery=new(socketPath);
        // Both components receive the same defensive key snapshot, not mutable
        // caller-owned configuration. They own and erase their respective copies.
        var secret=(byte[])key.Clone();
        try
        {
            producer=new(collectorId,secret,clock);
            try
            {
                verifier=new(collectorId,secret,clock);
                try { spool=new(spoolPath,verifier,clock,capacity); }
                catch { verifier.Dispose(); throw; }
            }
            catch { producer.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    /// <summary>Stage only independently verified source evidence. Stored means a
    /// local packet was published, NOT that the service acknowledged processing.
    /// The caller retains the original evidence/report for recovery; no automatic
    /// re-attestation or source deletion is performed.</summary>
    public async Task<DsnSpoolEnqueueResult> StageVerifiedAsync(RelayOutcomeEvidence evidence,
        ReadOnlyMemory<byte> wire,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ct.ThrowIfCancellationRequested();
        var packet=producer.Create(evidence,wire);
        if(packet is null) return DsnSpoolEnqueueResult.Rejected;
        try { return await spool.EnqueueAsync(packet,ct); }
        finally { CryptographicOperations.ZeroMemory(packet); }
    }

    /// <summary>Convenience for protected Postfix snapshots. The source must first
    /// establish authenticated submission, original queue generation and local
    /// outcome provenance independently of the report. Matching identities alone
    /// are not proof. Only this narrow snapshot grammar is supported.</summary>
    public Task<DsnSpoolEnqueueResult> StageVerifiedSnapshotsAsync(
        PostfixRecordIdentity envelopeIdentity,ReadOnlyMemory<byte> envelope,
        PostfixRecordIdentity outcomeIdentity,PostfixOutcomeLog kind,ReadOnlyMemory<byte> outcome,
        ReadOnlyMemory<byte> wire,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ct.ThrowIfCancellationRequested();
        var evidence=snapshots.Derive(envelopeIdentity,envelope,outcomeIdentity,kind,outcome);
        return evidence is null?Task.FromResult(DsnSpoolEnqueueResult.Rejected):StageVerifiedAsync(evidence,wire,ct);
    }

    /// <summary>Explicitly stage a report using an exact retained outcome from an
    /// already-owned private ledger. The caller must independently verify capture
    /// provenance and select the identity, token, kind and slot without using the
    /// report as authority. No implicit latest selection, automatic re-attestation
    /// or source removal. Exact report reservations persist while pending, quarantined or acknowledged.
    /// Duplicate is not a delivery acknowledgement. Owner keeps the ledger alive through the operation.</summary>
    public async Task<DsnSpoolEnqueueResult> StageRetainedOutcomeAsync(PostfixGenerationLedger ledger,
        PostfixRecordIdentity identity,Guid token,PostfixOutcomeLog kind,int slot,
        ReadOnlyMemory<byte> wire,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ArgumentNullException.ThrowIfNull(ledger);
        ct.ThrowIfCancellationRequested();
        var evidence=ledger.ReadRetainedEvidence(identity,token,kind,slot,snapshots);
        if(evidence is null) return DsnSpoolEnqueueResult.Rejected;
        ct.ThrowIfCancellationRequested();
        var packet=producer.Create(evidence,wire);
        if(packet is null) return DsnSpoolEnqueueResult.Rejected;
        try { return await spool.EnqueueRetainedAsync(packet,ct); }
        finally { CryptographicOperations.ZeroMemory(packet); }
    }

    // One persisted attempt only; no caller-supplied transport or acknowledgement.
    public async Task<DsnSpoolCycleResult> RunOneAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        ct.ThrowIfCancellationRequested();
        EnterDelivery();
        try { return await spool.RunOneAsync(delivery.SendAsync,ct); }
        finally { Volatile.Write(ref deliveryActive,0); }
    }

    /// <summary>Run one delivery cycle immediately, then wait after every cycle.
    /// The caller owns cancellation and must await termination before disposal.
    /// Unexpected spool failures propagate to the supervisor; no auto-restart.</summary>
    public async Task RunDeliveryPumpAsync(TimeSpan interval,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(interval<TimeSpan.FromSeconds(1) || interval>TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(interval));
        ct.ThrowIfCancellationRequested();
        EnterDelivery();
        try
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                await spool.RunOneAsync(delivery.SendAsync,ct);
                // Fixed delay, not a periodic timer: no catch-up burst after slow I/O.
                await Task.Delay(interval,ct);
            }
        }
        finally { Volatile.Write(ref deliveryActive,0); }
    }

    private void EnterDelivery()
    {
        if(Interlocked.CompareExchange(ref deliveryActive,1,0)!=0)
            throw new InvalidOperationException("A collector delivery operation is already active.");
    }

    public override string ToString()=>"DsnCollectorPipeline [redacted]";

    public void Dispose()
    {
        if(disposed) return;
        disposed=true;
        try { spool.Dispose(); }
        finally
        {
            verifier.Dispose();
            producer.Dispose();
        }
    }
}
