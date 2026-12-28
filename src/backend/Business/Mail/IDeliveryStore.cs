using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public sealed record DeliveryReference(Guid TenantId, Guid MessageId, Guid DeliveryId, [property: JsonIgnore] Guid LeaseId)
{
    public override string ToString() => "DeliveryReference [redacted]";
}

/// <param name="Ordinals">Positions, from 1, of the envelope recipients still waiting for a result.</param>
/// <param name="ScanPending">The organization requires a malware scan and this content has not passed one.</param>
/// <param name="Infected">A scanner found this content infected: it never leaves.</param>
public sealed record DeliveryAttachment(Guid UploadId, AttachmentDescriptor Descriptor, ContentReference Content,
    bool ScanPending, bool Infected = false)
{
    public override string ToString() => "DeliveryAttachment [redacted]";
}

public sealed record DeliveryLease(DeliveryReference Reference, TransportKind Kind, int Attempts,
    IReadOnlyList<int> Ordinals, [property: JsonIgnore] OutboxLease Message)
{
    /// <summary>The files of the message, in the order they were accepted.</summary>
    [JsonIgnore] public IReadOnlyList<DeliveryAttachment> Attachments { get; init; } = [];

    public override string ToString() => "DeliveryLease [redacted]";
}

/// <param name="Relay">The saved relay; null when a platform unit uses the deployment's relay.</param>
public sealed record DeliveryRoute(TransportSelectionStatus Status, long Revision, StoredRelaySecret? Relay = null);

public sealed record BegunHandoff(Guid FeedbackToken, IReadOnlyList<int> Ordinals)
{
    public override string ToString() => "BegunHandoff [redacted]";
}

public sealed record RecipientResult(int Ordinal, RecipientState State, int? Code = null, string? EnhancedStatus = null);

/// <summary>Delivery units through restricted functions; every call is fenced by the lease of the claim.</summary>
public interface IDeliveryStore
{
    Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds, CancellationToken ct);
    /// <summary>A claim that leaves these organizations' units where they are.</summary>
    Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds, IReadOnlyCollection<Guid> passedOver,
        CancellationToken ct) => ClaimAsync(kinds, ct);
    /// <returns>Null when the lease no longer holds.</returns>
    Task<DeliveryRoute?> RouteAsync(DeliveryReference reference, CancellationToken ct);
    /// <summary>Records the scan of one attachment of the leased message.</summary>
    Task<bool> RecordScanAsync(DeliveryReference reference, Guid uploadId, bool infected, CancellationToken ct) =>
        Task.FromResult(false);
    /// <returns>The return-path label when the unit's relay sends an aligned envelope sender, otherwise null.</returns>
    Task<string?> ReturnPathLabelAsync(DeliveryReference reference, CancellationToken ct);
    /// <returns>Null when nothing may be handed off; the store may already have finished the unit.</returns>
    Task<BegunHandoff?> BeginAsync(DeliveryReference reference, DkimHandoffRevision revision, long routeRevision,
        CancellationToken ct);
    /// <summary>Records one result for every recipient of the attempt.</summary>
    Task<bool> CompleteAsync(DeliveryReference reference, IReadOnlyList<RecipientResult> recipients, string? reason,
        TimeSpan retryAfter, CancellationToken ct);
    /// <summary>Gives a unit back without counting the attempt. Only before the handoff.</summary>
    Task<bool> ReleaseAsync(DeliveryReference reference, TimeSpan delay, CancellationToken ct);
}
