using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The organization's rules for attached files (001, US-001-04).</summary>
public static class AttachmentPolicyEndpoints
{
    public static void MapAttachmentPolicyEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/attachment-policy").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", Read);
        group.MapPost("", Save).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> Read(HttpContext http, AttachmentPolicyService service, IConfiguration configuration,
        CancellationToken ct)
    {
        if (await service.ReadAsync(TransportEndpoints.Actor(http), ct) is not { } stored) return Results.Forbid();
        var (policy, version) = stored;
        return Results.Ok(new
        {
            malwareScan = policy.ScanName,
            policy.MaxAttachmentsPerMessage,
            policy.MaxBytesPerAttachment,
            policy.MaxTotalBytesPerMessage,
            version,
            ceilings = new
            {
                maxAttachmentsPerMessage = AttachmentPolicy.CeilingAttachments,
                maxBytesPerMessage = AttachmentPolicy.CeilingBytes
            },
            attachmentsConfigured = EmailAttachmentsConfiguration.Enabled(configuration),
            scannerConfigured = EmailAttachmentsConfiguration.ScannerConfigured(configuration)
        });
    }

    private static async Task<IResult> Save(SaveRequest request, HttpContext http, AttachmentPolicyService service,
        CancellationToken ct) =>
        await service.SaveAsync(TransportEndpoints.Actor(http), request.MalwareScan, request.MaxAttachmentsPerMessage,
                request.MaxBytesPerAttachment, request.MaxTotalBytesPerMessage, request.ExpectedVersion, ct) switch
        {
            AttachmentPolicyOutcome.Done => Results.NoContent(),
            AttachmentPolicyOutcome.Forbidden => Results.Forbid(),
            AttachmentPolicyOutcome.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict),
            _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
        };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SaveRequest(string? MalwareScan, int? MaxAttachmentsPerMessage, long? MaxBytesPerAttachment,
        long? MaxTotalBytesPerMessage, long? ExpectedVersion);
}
