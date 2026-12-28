namespace Rystem.CommunicationServices.Domains.Mail;

public enum MalwareScan { Off, Required }

/// <summary>An organization's rules for the files its applications attach (001-FR-004, FR-019). They only lower the
/// platform ceilings.</summary>
public sealed record AttachmentPolicy
{
    public const int CeilingAttachments = 20;
    public const long CeilingBytes = 52_428_800;

    private AttachmentPolicy(MalwareScan scan, int count, long perAttachment, long total) =>
        (MalwareScan, MaxAttachmentsPerMessage, MaxBytesPerAttachment, MaxTotalBytesPerMessage) = (scan, count, perAttachment, total);

    public MalwareScan MalwareScan { get; }
    /// <summary>Zero turns attachments off.</summary>
    public int MaxAttachmentsPerMessage { get; }
    public long MaxBytesPerAttachment { get; }
    public long MaxTotalBytesPerMessage { get; }
    public bool AttachmentsEnabled => MaxAttachmentsPerMessage > 0;
    public string ScanName => MalwareScan == MalwareScan.Required ? "required" : "off";

    /// <summary>What an organization that stored nothing has.</summary>
    public static AttachmentPolicy Default { get; } = new(MalwareScan.Required, CeilingAttachments, CeilingBytes, CeilingBytes);

    public static AttachmentPolicy? TryCreate(string? malwareScan, int? count, long? perAttachment, long? total) =>
        malwareScan is "off" or "required" && count is >= 0 and <= CeilingAttachments &&
        perAttachment >= 1 && total is >= 1 and <= CeilingBytes && perAttachment <= total
            ? new(malwareScan == "required" ? MalwareScan.Required : MalwareScan.Off, count.Value, perAttachment.Value, total.Value)
            : null;
}
