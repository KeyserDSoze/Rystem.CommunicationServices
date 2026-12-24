using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class PublicEmailEndpoints
{
    public const int MaximumRequestBytes=64*1024;
    public const string Route="/api/email/messages";
    public const string DescriptionRoute="/api/email/openapi.json";
    /// <summary>Every member the submission parser accepts; the published description must list the same set.</summary>
    public static readonly IReadOnlySet<string> RequestProperties=new HashSet<string>(StringComparer.Ordinal)
        {"senderId","from","recipients","cc","bcc","replyTo","subject","textBody","htmlBody"};
    // Hand-maintained and held to the implementation by OpenApiContractTests.
    private static readonly byte[] Description=ReadDescription();

    public static void MapPublicEmailEndpoints(this WebApplication app)
    {
        // No MVC/body binding before the endpoint's ingress admission. Admin
        // cookies and principals have no authority over either route.
        app.MapPost(Route,SubmitAsync).AllowAnonymous();
        app.MapGet(Route+"/{id:guid}",StatusAsync).AllowAnonymous();
        app.MapGet(DescriptionRoute,Describe).AllowAnonymous();
    }

    private static IResult Describe(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";
        return http.Request.IsHttps?Results.Bytes(Description,"application/json"):Results.BadRequest();
    }

    private static byte[] ReadDescription()
    {
        using var source=typeof(PublicEmailEndpoints).Assembly.GetManifestResourceStream("email-v1.json")
            ?? throw new InvalidOperationException("The public API description is missing from the build.");
        using var buffer=new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static IResult IngressFailure(HttpContext http,ApiKeyIngressStatus status)
    {
        if(status==ApiKeyIngressStatus.Invalid)
        {
            http.Response.Headers.WWWAuthenticate="Bearer";
            return Results.Unauthorized();
        }
        return status switch
        {
            ApiKeyIngressStatus.Throttled=>Results.StatusCode(StatusCodes.Status429TooManyRequests),
            ApiKeyIngressStatus.InsecureTransport or ApiKeyIngressStatus.InvalidProxy=>Results.BadRequest(),
            _=>Results.StatusCode(StatusCodes.Status500InternalServerError)
        };
    }

    private static Task<IResult> SubmitAsync(HttpContext http,ApiKeyIngress ingress,
        ApiKeySendAuthorizationService authorization,EmailOutboxService outbox,PublicEmailRequestBudget budget,CancellationToken ct)=>
        budget.RunAsync(http,ct,token=>SubmitCoreAsync(http,ingress,authorization,outbox,token));

    private static async Task<IResult> SubmitCoreAsync(HttpContext http,ApiKeyIngress ingress,
        ApiKeySendAuthorizationService authorization,EmailOutboxService outbox,CancellationToken ct)
    {
        var admitted=await ingress.AuthenticateAsync(http,ct);
        if(admitted.Status!=ApiKeyIngressStatus.Authenticated || admitted.Identity is null)
            return IngressFailure(http,admitted.Status);
        var keys=http.Request.Headers["Idempotency-Key"];
        var key=keys.Count==1?keys[0]:null;
        if(!EmailSubmission.IsValidIdempotencyKey(key)) return Results.BadRequest();
        if(!http.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if(http.Request.ContentLength>MaximumRequestBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        // Kestrel also has a 64 KiB limit, but enforce it independently for
        // chunked bodies and alternate/test hosting implementations.
        var bytes=new byte[MaximumRequestBytes+1];
        EmailSubmission? submission;
        try
        {
            var count=0;
            while(count<bytes.Length)
            {
                var read=await http.Request.Body.ReadAsync(bytes.AsMemory(count),ct);
                if(read==0) break;
                count+=read;
            }
            if(count>MaximumRequestBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            // JsonDocument can defer string decoding; reject malformed UTF-8 before parsing.
            _=new UTF8Encoding(false,true).GetCharCount(bytes.AsSpan(0,count));
            using var document=JsonDocument.Parse(bytes.AsMemory(0,count),new JsonDocumentOptions{MaxDepth=8});
            submission=ParseSubmission(document.RootElement,key!);
        }
        catch(JsonException) { return Results.BadRequest(); }
        catch(DecoderFallbackException) { return Results.BadRequest(); }
        catch(InvalidOperationException) { return Results.BadRequest(); } // invalid JSON string decoding
        catch(BadHttpRequestException e) when(e.StatusCode==StatusCodes.Status413PayloadTooLarge)
        { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if(submission is null) return Results.BadRequest();
        var fence=await authorization.AuthorizeAsync(admitted.Identity,submission.SenderId,submission.From,ct);
        if(fence is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var result=await outbox.EnqueueAsync(fence,submission,ct);
        switch(result.Status)
        {
            case OutboxEnqueueStatus.Enqueued:
            case OutboxEnqueueStatus.Duplicate:
                if(result.MessageId is not Guid id || id==Guid.Empty)
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                return Results.Accepted(Route+"/"+id.ToString("D"),
                    new {messageId=id,duplicate=result.Status==OutboxEnqueueStatus.Duplicate});
            case OutboxEnqueueStatus.Conflict:
                return Results.Conflict(new {code="idempotency_conflict"});
            case OutboxEnqueueStatus.RecipientSuppressed:
                return Results.Conflict(new {code="recipient_suppressed"});
            case OutboxEnqueueStatus.TransportNotConfigured:
                return Results.Conflict(new {code="transport_not_configured"});
            case OutboxEnqueueStatus.Throttled:
                http.Response.Headers.RetryAfter="60";
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            case OutboxEnqueueStatus.CapacityExceeded:
                http.Response.Headers.RetryAfter="60";
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            default:
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    private static EmailSubmission? ParseSubmission(JsonElement root,string key)
    {
        if(root.ValueKind!=JsonValueKind.Object) return null;
        Guid sender=Guid.Empty;
        string? from=null,subject=null,textBody=null,htmlBody=null;
        List<string?>? recipients=null,cc=null,bcc=null,replyTo=null;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in root.EnumerateObject())
        {
            if(!RequestProperties.Contains(property.Name) || !seen.Add(property.Name)) return null;
            var value=property.Value;
            switch(property.Name)
            {
                case "senderId" when value.ValueKind==JsonValueKind.String && value.TryGetGuid(out var id):
                    sender=id; break;
                case "from" when value.ValueKind==JsonValueKind.String:
                    from=value.GetString(); break;
                case "subject" when value.ValueKind==JsonValueKind.String:
                    subject=value.GetString(); break;
                case "textBody" when value.ValueKind==JsonValueKind.String:
                    textBody=value.GetString(); break;
                case "textBody" when value.ValueKind==JsonValueKind.Null:
                    textBody=null; break;
                case "htmlBody" when value.ValueKind==JsonValueKind.String:
                    htmlBody=value.GetString(); break;
                case "htmlBody" when value.ValueKind==JsonValueKind.Null:
                    htmlBody=null; break;
                case "recipients" when value.ValueKind==JsonValueKind.Array:
                    if((recipients=Addresses(value,EmailSubmission.MaximumRecipients)) is null) return null;
                    break;
                case "cc" when value.ValueKind==JsonValueKind.Array:
                    if((cc=Addresses(value,EmailSubmission.MaximumRecipients)) is null) return null;
                    break;
                case "bcc" when value.ValueKind==JsonValueKind.Array:
                    if((bcc=Addresses(value,EmailSubmission.MaximumRecipients)) is null) return null;
                    break;
                case "replyTo" when value.ValueKind==JsonValueKind.Array:
                    if((replyTo=Addresses(value,EmailSubmission.MaximumReplyTo)) is null) return null;
                    break;
                case "cc" or "bcc" or "replyTo" when value.ValueKind==JsonValueKind.Null:
                    break;
                default: return null;
            }
        }
        return EmailSubmission.TryCreate(sender,from,recipients,subject,textBody,htmlBody,key,cc,bcc,replyTo);
    }

    private static List<string?>? Addresses(JsonElement value,int maximum)
    {
        if(value.GetArrayLength()>maximum) return null;
        var addresses=new List<string?>();
        foreach(var item in value.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.String) return null;
            addresses.Add(item.GetString());
        }
        return addresses;
    }

    private static Task<IResult> StatusAsync(Guid id,HttpContext http,ApiKeyIngress ingress,
        OutboxStatusService status,PublicEmailRequestBudget budget,CancellationToken ct)=>
        budget.RunAsync(http,ct,token=>StatusCoreAsync(id,http,ingress,status,token),PublicEmailOperation.Status);

    private static async Task<IResult> StatusCoreAsync(Guid id,HttpContext http,ApiKeyIngress ingress,
        OutboxStatusService status,CancellationToken ct)
    {
        var admitted=await ingress.AuthenticateAsync(http,ct);
        if(admitted.Status!=ApiKeyIngressStatus.Authenticated || admitted.Identity is null)
            return IngressFailure(http,admitted.Status);
        var found=await status.ReadAsync(admitted.Identity,id,ct);
        if(found is null) return Results.NotFound();
        return Results.Ok(new
        {
            messageId=found.MessageId,
            state=found.State switch
            {
                OutboxMessageState.Pending=>"pending",OutboxMessageState.Leased=>"leased",
                OutboxMessageState.HandingOff=>"handing_off",OutboxMessageState.AcceptedByTransport=>"accepted_by_transport",
                OutboxMessageState.Failed=>"failed",OutboxMessageState.Uncertain=>"uncertain",
                _=>throw new InvalidOperationException("Unsupported outbox state.")
            },
            attemptCount=found.AttemptCount,createdAt=found.CreatedAt,completedAt=found.CompletedAt,
            failure=found.Failure switch
            {
                null=>null,OutboxMessageFailure.RetryExhausted=>"retry_exhausted",
                OutboxMessageFailure.HandoffUnknown=>"handoff_unknown",
                OutboxMessageFailure.AuthorizationDenied=>"authorization_denied",
                OutboxMessageFailure.PermanentFailure=>"permanent_failure",
                OutboxMessageFailure.RecipientSuppressed=>"recipient_suppressed",
                OutboxMessageFailure.Expired=>"expired",
                _=>throw new InvalidOperationException("Unsupported outbox failure.")
            },
            temporaryBounces=found.TemporaryBounces,hardBounces=found.HardBounces
        });
    }
}
