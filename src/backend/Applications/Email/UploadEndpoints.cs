using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Staged uploads (001-US-02): one request per file, the body is the file itself. Everything that can be
/// refused is refused before the body is read, and nothing answered names the file.</summary>
public static class UploadEndpoints
{
    public const string Route = "/api/email/uploads";
    private const string FileName = "Rystem-File-Name";

    public static void MapUploadEndpoints(this WebApplication app)
    {
        // Written out: the route contract of the edges (tools/containers) reads them.
        app.MapPost("/api/email/uploads", UploadAsync).AllowAnonymous();
        app.MapGet("/api/email/uploads/{id:guid}", ReadAsync).AllowAnonymous();
        app.MapDelete("/api/email/uploads/{id:guid}", DeleteAsync).AllowAnonymous();
    }

    private static Task<IResult> UploadAsync(HttpContext http, ApiKeyIngress ingress,
        ApiKeySendAuthorizationService authorization, IConfiguration configuration, PublicEmailRequestBudget budget,
        CancellationToken ct)
    {
        // This request only: every other route keeps the small limit. Set before anything can refuse, because a
        // refusal often leaves while the file is still arriving: Kestrel discards the rest of a body within the
        // limit, and otherwise closes the connection, which a proxy in front reports as 502.
        if (http.Request.ContentLength is { } length && length <= AttachmentDescriptor.MaximumLength &&
            http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = length;
        return budget.RunAsync(http, ct,
            token => UploadCoreAsync(http, ingress, authorization, Service(http, configuration), budget, token),
            PublicEmailOperation.Upload);
    }

    private static Task<IResult> ReadAsync(Guid id, HttpContext http, ApiKeyIngress ingress, IConfiguration configuration,
        PublicEmailRequestBudget budget, CancellationToken ct) =>
        budget.RunAsync(http, ct, async token =>
        {
            var admitted = await ingress.AuthenticateAsync(http, token);
            if (admitted.Status != ApiKeyIngressStatus.Authenticated || admitted.Identity is null)
                return PublicEmailEndpoints.IngressFailure(http, admitted.Status);
            if (Service(http, configuration) is not { } uploads) return Disabled();
            return await uploads.ReadAsync(admitted.Identity, id, token) is { } found
                ? Results.Ok(new
                {
                    uploadId = found.Id, state = Name(found.State), length = found.Length, sha256 = found.Sha256,
                    scan = found.Scan, expiresAt = found.ExpiresAt
                })
                : Results.NotFound();
        }, PublicEmailOperation.Status);

    private static Task<IResult> DeleteAsync(Guid id, HttpContext http, ApiKeyIngress ingress, IConfiguration configuration,
        PublicEmailRequestBudget budget, CancellationToken ct) =>
        budget.RunAsync(http, ct, async token =>
        {
            var admitted = await ingress.AuthenticateAsync(http, token);
            if (admitted.Status != ApiKeyIngressStatus.Authenticated || admitted.Identity is null)
                return PublicEmailEndpoints.IngressFailure(http, admitted.Status);
            if (Service(http, configuration) is not { } uploads) return Disabled();
            return await uploads.DeleteAsync(admitted.Identity, id, token) ? Results.NoContent() : Results.NotFound();
        }, PublicEmailOperation.Status);

    private static UploadService? Service(HttpContext http, IConfiguration configuration) =>
        EmailAttachmentsConfiguration.Enabled(configuration) ? http.RequestServices.GetRequiredService<UploadService>() : null;

    private static async Task<IResult> UploadCoreAsync(HttpContext http, ApiKeyIngress ingress,
        ApiKeySendAuthorizationService authorization, UploadService? uploads, PublicEmailRequestBudget budget,
        CancellationToken ct)
    {
        var admitted = await ingress.AuthenticateAsync(http, ct);
        if (admitted.Status != ApiKeyIngressStatus.Authenticated || admitted.Identity is null)
            return PublicEmailEndpoints.IngressFailure(http, admitted.Status);
        if (uploads is null) return Disabled();
        using var place = budget.TryUpload(admitted.Identity.TenantId, admitted.Identity.KeyId);
        if (place is null)
        {
            http.Response.Headers.RetryAfter = "5";
            return Refused(StatusCodes.Status429TooManyRequests, "upload_concurrency_limit");
        }
        var key = Header(http, "Idempotency-Key");
        if (!EmailSubmission.IsValidIdempotencyKey(key)) return Results.BadRequest();
        if (AttachmentDescriptor.NormalizeMediaType(Header(http, "Content-Type")) is not { } type)
            return Refused(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type");
        if (!Guid.TryParseExact(Header(http, "Rystem-Sender-Id"), "D", out var sender) ||
            Header(http, "Rystem-From") is not { Length: > 0 } from ||
            AttachmentDescriptor.NormalizeFileName(Decode(Header(http, FileName))) is not { } name ||
            Header(http, "Rystem-Content-SHA256") is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit))
            return Results.BadRequest();
        if (http.Request.ContentLength is not { } length) return Results.StatusCode(StatusCodes.Status411LengthRequired);
        if (length > AttachmentDescriptor.MaximumLength)
            return Refused(StatusCodes.Status413PayloadTooLarge, "attachment_limit_exceeded");
        if (AttachmentDescriptor.TryCreate(name, type, length, digest) is not { } file) return Results.BadRequest();
        var fence = await authorization.AuthorizeAsync(admitted.Identity, sender, from, ct);
        if (fence is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        // The rate asked for here is stricter than the server's own, whose refusal carries no code.
        if (http.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } serverRate) serverRate.MinDataRate = null;
        await using var body = new PacedUploadBody(http.Request.Body, budget.Pace);
        var result = await uploads.UploadAsync(fence, key!, file, body, ct);
        if (!body.TooSlow) return Answer(http, result);
        http.Response.Headers.Connection = "close";
        return Refused(StatusCodes.Status408RequestTimeout, "upload_too_slow");
    }

    private static IResult Answer(HttpContext http, UploadResult result)
    {
        IResult Retry(string code)
        {
            http.Response.Headers.RetryAfter = "60";
            return Refused(StatusCodes.Status503ServiceUnavailable, code);
        }
        switch (result.Status)
        {
            case UploadStatus.Created:
            case UploadStatus.Duplicate:
                var upload = result.Upload!;
                var body = new
                {
                    uploadId = upload.Id, state = Name(upload.State), length = upload.Length, sha256 = upload.Sha256,
                    scan = upload.Scan, expiresAt = upload.ExpiresAt, duplicate = result.Status == UploadStatus.Duplicate
                };
                return result.Status == UploadStatus.Created
                    ? Results.Created(Route + "/" + upload.Id.ToString("D"), body) : Results.Ok(body);
            case UploadStatus.Conflict:
                return Refused(StatusCodes.Status409Conflict, "idempotency_conflict");
            case UploadStatus.InProgress:
                return Refused(StatusCodes.Status409Conflict, "upload_in_progress");
            case UploadStatus.Gone:
                return Refused(StatusCodes.Status409Conflict, "upload_unavailable");
            case UploadStatus.Disabled:
                return Disabled();
            case UploadStatus.TooLarge:
                return Refused(StatusCodes.Status413PayloadTooLarge, "attachment_limit_exceeded");
            case UploadStatus.MalwareDetected:
                return Refused(StatusCodes.Status422UnprocessableEntity, "malware_detected");
            case UploadStatus.ContentMismatch:
                return Refused(StatusCodes.Status400BadRequest, "content_mismatch");
            case UploadStatus.QuotaExceeded:
                return Retry("storage_capacity_exceeded");
            case UploadStatus.ScannerUnavailable:
                return Retry("scanner_unavailable");
            case UploadStatus.StorageUnavailable:
                return Retry("content_storage_unavailable");
            default:
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    private static IResult Refused(int status, string code) => Results.Json(new { code }, statusCode: status);

    private static IResult Disabled() => Refused(StatusCodes.Status422UnprocessableEntity, "attachments_disabled");

    private static string Name(UploadState state) => state switch
    {
        UploadState.Receiving => "receiving", UploadState.Ready => "ready", UploadState.Rejected => "rejected",
        UploadState.Deleted => "deleted", UploadState.Expired => "expired",
        _ => throw new InvalidOperationException("Unsupported upload state.")
    };

    private static string? Header(HttpContext http, string name) =>
        http.Request.Headers[name] is { Count: 1 } values ? values[0] : null;

    /// <summary>Percent-encoded UTF-8, strictly: visible ASCII and %XX, and the bytes are valid UTF-8.</summary>
    private static string? Decode(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 4096) return null;
        var bytes = new byte[value.Length];
        var count = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '%')
            {
                if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2]))
                    return null;
                bytes[count++] = Convert.ToByte(value.Substring(i + 1, 2), 16);
                i += 2;
            }
            else if (c is > ' ' and < '\u007f') bytes[count++] = (byte)c;
            else return null;
        }
        try { return new UTF8Encoding(false, true).GetString(bytes, 0, count); }
        catch (DecoderFallbackException) { return null; }
    }
}
