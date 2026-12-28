using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Templates;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

public static class PublicEmailEndpoints
{
    public const int MaximumRequestBytes=64*1024;
    public const string Route="/api/email/messages";
    public const string DescriptionRoute="/api/email/openapi.json";
    /// <summary>Every member the submission parser accepts; the published description must list the same set.</summary>
    public static readonly IReadOnlySet<string> RequestProperties=new HashSet<string>(StringComparer.Ordinal)
        {"senderId","from","recipients","cc","bcc","replyTo","subject","textBody","htmlBody",
            "templateId","templateVersion","variables","unsubscribe","attachments"};
    // Hand-maintained and held to the implementation by OpenApiContractTests.
    private static readonly byte[] Description=ReadDescription();

    public static void MapPublicEmailEndpoints(this WebApplication app)
    {
        // No MVC/body binding before the endpoint's ingress admission. Admin
        // cookies and principals have no authority over either route.
        app.MapPost(Route,SubmitAsync).AllowAnonymous();
        app.MapGet(Route+"/{id:guid}",StatusAsync).AllowAnonymous();
        app.MapGet(Route+"/{id:guid}/events",EventsAsync).AllowAnonymous();
        app.MapGet(DescriptionRoute,Describe).AllowAnonymous();
        app.MapUnsubscribeEndpoints();
        app.MapUploadEndpoints();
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

    internal static IResult IngressFailure(HttpContext http,ApiKeyIngressStatus status)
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
        ApiKeySendAuthorizationService authorization,EmailOutboxService outbox,TemplatedSendService templates,
        IConfiguration configuration,PublicEmailRequestBudget budget,CancellationToken ct)=>
        budget.RunAsync(http,ct,token=>SubmitCoreAsync(http,ingress,authorization,outbox,
            EmailTemplatesConfiguration.Enabled(configuration)?templates:null,budget,token));

    private static async Task<IResult> SubmitCoreAsync(HttpContext http,ApiKeyIngress ingress,
        ApiKeySendAuthorizationService authorization,EmailOutboxService outbox,TemplatedSendService? templates,
        PublicEmailRequestBudget budget,CancellationToken ct)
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
        TemplatedSendRequest? templated;
        bool invalidUnsubscribe;
        IReadOnlyList<Guid> uploads;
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
            // Deep enough for variables past their bound to be named as such.
            using var document=JsonDocument.Parse(bytes.AsMemory(0,count),new JsonDocumentOptions{MaxDepth=32});
            (submission,templated,invalidUnsubscribe,uploads)=ParseSubmission(document.RootElement,key!);
        }
        catch(JsonException) { return Results.BadRequest(); }
        catch(DecoderFallbackException) { return Results.BadRequest(); }
        catch(InvalidOperationException) { return Results.BadRequest(); } // invalid JSON string decoding
        catch(BadHttpRequestException e) when(e.StatusCode==StatusCodes.Status413PayloadTooLarge)
        { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if(invalidUnsubscribe) return Results.BadRequest(new {code="invalid_unsubscribe"});
        var envelope=submission??templated?.Envelope;
        if(envelope is null) return Results.BadRequest();
        var fence=await authorization.AuthorizeAsync(admitted.Identity,envelope.SenderId,envelope.From,ct);
        if(fence is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if(templated is not null)
        {
            var sent=templates is null?new(TemplatedSendStatus.Unavailable):await templates.SendAsync(fence,templated,ct);
            if(sent.Refusal is { } held) budget.Refused(held.Reason);
            return Templated(http,sent);
        }
        var result=await outbox.EnqueueAsync(fence,submission!,uploads,ct);
        if(result.Refusal is { } refusal) budget.Refused(refusal.Reason);
        switch(result.Status)
        {
            case OutboxEnqueueStatus.Enqueued:
            case OutboxEnqueueStatus.Duplicate:
                if(result.MessageId is not Guid id || id==Guid.Empty)
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                return Results.Accepted(Route+"/"+id.ToString("D"),
                    new {messageId=id,duplicate=result.Status==OutboxEnqueueStatus.Duplicate});
            case OutboxEnqueueStatus.SendingRefused:
                return SendingRefused(http,result.Refusal!);
            default:
                return Outcome(http,result.Status);
        }
    }

    /// <summary>The sending limits or the pause refused the whole message: nothing was stored (015).</summary>
    private static IResult SendingRefused(HttpContext http,SendingRefusal refusal)
    {
        switch(refusal.Reason)
        {
            case SendingRefusalReason.Paused:
                return Results.Json(new {code="sending_paused"},statusCode:StatusCodes.Status403Forbidden);
            case SendingRefusalReason.TooManyRecipients:
                return Results.Json(new {code="too_many_recipients",maximum=refusal.Limit},
                    statusCode:StatusCodes.Status422UnprocessableEntity);
            default:
                http.Response.Headers.RetryAfter=refusal.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return Results.Json(new {code="sending_limit_reached",window=refusal.Window,
                    retryAfterSeconds=refusal.RetryAfterSeconds},statusCode:StatusCodes.Status429TooManyRequests);
        }
    }

    private static IResult Outcome(HttpContext http,OutboxEnqueueStatus status)
    {
        switch(status)
        {
            case OutboxEnqueueStatus.Conflict:
                return Results.Conflict(new {code="idempotency_conflict"});
            case OutboxEnqueueStatus.RecipientSuppressed:
                return Results.Conflict(new {code="recipient_suppressed"});
            // One code for every reference that cannot be used, whatever the reason.
            case OutboxEnqueueStatus.UploadUnavailable:
                return Results.Conflict(new {code="upload_unavailable"});
            case OutboxEnqueueStatus.AttachmentScanRequired:
                return Results.Conflict(new {code="attachment_scan_required"});
            case OutboxEnqueueStatus.AttachmentLimitExceeded:
                return Results.Json(new {code="attachment_limit_exceeded"},statusCode:StatusCodes.Status422UnprocessableEntity);
            case OutboxEnqueueStatus.AttachmentsDisabled:
                return Results.Json(new {code="attachments_disabled"},statusCode:StatusCodes.Status422UnprocessableEntity);
            // Nothing of the message or of the rules that judged it is answered (015).
            case OutboxEnqueueStatus.ContentRejected:
                return Results.Json(new {code="content_rejected"},statusCode:StatusCodes.Status422UnprocessableEntity);
            case OutboxEnqueueStatus.ContentUnchecked:
                http.Response.Headers.RetryAfter="60";
                return Results.Json(new {code="content_check_unavailable"},statusCode:StatusCodes.Status503ServiceUnavailable);
            case OutboxEnqueueStatus.SubscriptionInactive:
                return Results.Json(new {code="subscription_inactive"},statusCode:StatusCodes.Status403Forbidden);
            case OutboxEnqueueStatus.ServiceArchived:
                return Results.Json(new {code="service_archived"},statusCode:StatusCodes.Status403Forbidden);
            case OutboxEnqueueStatus.TransportNotConfigured:
                return Results.Conflict(new {code="transport_not_configured"});
            case OutboxEnqueueStatus.SenderDomainNotReady:
                return Results.Conflict(new {code="sender_domain_not_ready"});
            case OutboxEnqueueStatus.RecipientUnsubscribed:
                return Results.Conflict(new {code="recipient_unsubscribed"});
            case OutboxEnqueueStatus.UnsubscribeUnavailable:
                return Results.Conflict(new {code="unsubscribe_unavailable"});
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

    private static IResult Templated(HttpContext http,TemplatedSendResult result)
    {
        static IResult Refused(int status,string code)=>Results.Json(new {code},statusCode:status);
        static IResult Named(string code,string? variable)=>
            Results.Json(new {code,variable},statusCode:StatusCodes.Status400BadRequest);
        switch(result.Status)
        {
            case TemplatedSendStatus.Enqueued:
            case TemplatedSendStatus.Duplicate:
                if(result.MessageId is not Guid id || id==Guid.Empty || result.Version is not int version)
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                return Results.Accepted(Route+"/"+id.ToString("D"),new
                    {messageId=id,duplicate=result.Status==TemplatedSendStatus.Duplicate,templateVersion=version});
            case TemplatedSendStatus.Unavailable:
                return Refused(StatusCodes.Status403Forbidden,"template_unavailable");
            case TemplatedSendStatus.InvalidVariables:
                return Refused(StatusCodes.Status400BadRequest,"invalid_template_variables");
            case TemplatedSendStatus.MissingVariable:
                return Named("missing_template_variable",result.Variable);
            case TemplatedSendStatus.InvalidVariable:
                return Named("invalid_template_variable",result.Variable);
            case TemplatedSendStatus.RenderedTooLarge:
                return Refused(StatusCodes.Status400BadRequest,"template_rendered_too_large");
            case TemplatedSendStatus.RenderedEmpty:
                return Refused(StatusCodes.Status400BadRequest,"template_rendered_empty");
            case TemplatedSendStatus.InvalidSubject:
                return Refused(StatusCodes.Status400BadRequest,"invalid_rendered_subject");
            case TemplatedSendStatus.SendingRefused:
                return SendingRefused(http,result.Refusal!);
            default:
                return Outcome(http,result.Status switch
                {
                    TemplatedSendStatus.Conflict=>OutboxEnqueueStatus.Conflict,
                    TemplatedSendStatus.SubscriptionInactive=>OutboxEnqueueStatus.SubscriptionInactive,
                    TemplatedSendStatus.ServiceArchived=>OutboxEnqueueStatus.ServiceArchived,
                    TemplatedSendStatus.RecipientSuppressed=>OutboxEnqueueStatus.RecipientSuppressed,
                    TemplatedSendStatus.TransportNotConfigured=>OutboxEnqueueStatus.TransportNotConfigured,
                    TemplatedSendStatus.SenderDomainNotReady=>OutboxEnqueueStatus.SenderDomainNotReady,
                    TemplatedSendStatus.RecipientUnsubscribed=>OutboxEnqueueStatus.RecipientUnsubscribed,
                    TemplatedSendStatus.UnsubscribeUnavailable=>OutboxEnqueueStatus.UnsubscribeUnavailable,
                    TemplatedSendStatus.Throttled=>OutboxEnqueueStatus.Throttled,
                    TemplatedSendStatus.CapacityExceeded=>OutboxEnqueueStatus.CapacityExceeded,
                    TemplatedSendStatus.ContentRejected=>OutboxEnqueueStatus.ContentRejected,
                    TemplatedSendStatus.ContentUnchecked=>OutboxEnqueueStatus.ContentUnchecked,
                    TemplatedSendStatus.UploadUnavailable=>OutboxEnqueueStatus.UploadUnavailable,
                    TemplatedSendStatus.AttachmentsDisabled=>OutboxEnqueueStatus.AttachmentsDisabled,
                    TemplatedSendStatus.AttachmentLimitExceeded=>OutboxEnqueueStatus.AttachmentLimitExceeded,
                    TemplatedSendStatus.AttachmentScanRequired=>OutboxEnqueueStatus.AttachmentScanRequired,
                    _=>OutboxEnqueueStatus.Denied
                });
        }
    }

    /// <summary>Either inline content or a template; both null when the request is neither.</summary>
    private static (EmailSubmission? Inline,TemplatedSendRequest? Templated,bool InvalidUnsubscribe,IReadOnlyList<Guid> Uploads)
        ParseSubmission(JsonElement root,string key)
    {
        if(root.ValueKind!=JsonValueKind.Object) return default;
        Guid sender=Guid.Empty;
        Guid? template=null;
        int? version=null;
        TemplateVariables? variables=TemplateVariables.Empty;
        string? from=null,subject=null,textBody=null,htmlBody=null;
        List<string?>? recipients=null,cc=null,bcc=null,replyTo=null;
        UnsubscribeRequest? unsubscribe=null;
        IReadOnlyList<Guid> uploads=[];
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in root.EnumerateObject())
        {
            if(!RequestProperties.Contains(property.Name) || !seen.Add(property.Name)) return default;
            var value=property.Value;
            switch(property.Name)
            {
                case "unsubscribe" when value.ValueKind==JsonValueKind.Null:
                    break;
                case "unsubscribe":
                    if((unsubscribe=Unsubscribe(value)) is null) return (null,null,true,[]);
                    break;
                case "senderId" when value.ValueKind==JsonValueKind.String && value.TryGetGuid(out var id):
                    sender=id; break;
                case "from" when value.ValueKind==JsonValueKind.String:
                    from=value.GetString(); break;
                case "subject" when value.ValueKind==JsonValueKind.String:
                    subject=value.GetString(); break;
                // Only the template form allows it; inline mail without a subject is refused below.
                case "subject" when value.ValueKind==JsonValueKind.Null:
                    break;
                case "templateId" when value.ValueKind==JsonValueKind.String && value.TryGetGuid(out var chosen):
                    template=chosen; break;
                case "templateVersion" when value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out var number):
                    version=number; break;
                case "variables" when value.ValueKind!=JsonValueKind.Null:
                    variables=TemplateVariablesJson.Read(value); break;
                case "templateVersion" or "variables" when value.ValueKind==JsonValueKind.Null:
                    break;
                case "textBody" when value.ValueKind==JsonValueKind.String:
                    textBody=value.GetString(); break;
                case "textBody" when value.ValueKind==JsonValueKind.Null:
                    textBody=null; break;
                case "htmlBody" when value.ValueKind==JsonValueKind.String:
                    htmlBody=value.GetString(); break;
                case "htmlBody" when value.ValueKind==JsonValueKind.Null:
                    htmlBody=null; break;
                case "recipients" when value.ValueKind==JsonValueKind.Array:
                    if((recipients=Addresses(value,EmailSubmission.MaximumRecipients)) is null) return default;
                    break;
                case "cc" when value.ValueKind==JsonValueKind.Array:
                    if((cc=Addresses(value,EmailSubmission.MaximumRecipients)) is null) return default;
                    break;
                case "bcc" when value.ValueKind==JsonValueKind.Array:
                    if((bcc=Addresses(value,EmailSubmission.MaximumRecipients)) is null) return default;
                    break;
                case "replyTo" when value.ValueKind==JsonValueKind.Array:
                    if((replyTo=Addresses(value,EmailSubmission.MaximumReplyTo)) is null) return default;
                    break;
                case "cc" or "bcc" or "replyTo" or "attachments" when value.ValueKind==JsonValueKind.Null:
                    break;
                case "attachments" when value.ValueKind==JsonValueKind.Array:
                    if(Uploads(value) is not { } chosenUploads) return default;
                    uploads=chosenUploads;
                    break;
                default: return default;
            }
        }
        // A hosted link identifies the one recipient who may use it.
        if(unsubscribe?.Mode==UnsubscribeMode.Hosted && (recipients?.Count!=1 || cc is {Count:>0} || bcc is {Count:>0}))
            return (null,null,true,[]);
        if(seen.Contains("templateId"))
            return subject is null && textBody is null && htmlBody is null
                ? (null,TemplatedSendRequest.TryCreate(sender,from,recipients,cc,bcc,replyTo,key,template!.Value,version,variables,
                    unsubscribe,uploads),false,uploads)
                : default;
        return seen.Contains("templateVersion") || seen.Contains("variables") ? default
            : (EmailSubmission.TryCreate(sender,from,recipients,subject,textBody,htmlBody,key,cc,bcc,replyTo,unsubscribe),null,false,
                uploads);
    }

    /// <returns>Null unless it lists at most twenty different uploads, each as exactly one uploadId.</returns>
    private static List<Guid>? Uploads(JsonElement value)
    {
        if(value.GetArrayLength()>EmailSubmission.MaximumAttachments) return null;
        var uploads=new List<Guid>();
        foreach(var item in value.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object) return null;
            var members=item.EnumerateObject().ToArray();
            if(members.Length!=1 || members[0].Name!="uploadId" || members[0].Value.ValueKind!=JsonValueKind.String ||
                !members[0].Value.TryGetGuid(out var id) || id==Guid.Empty || uploads.Contains(id)) return null;
            uploads.Add(id);
        }
        return uploads;
    }

    private static UnsubscribeRequest? Unsubscribe(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object) return null;
        string? mode=null,url=null,mailto=null;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in value.EnumerateObject())
        {
            if(!seen.Add(property.Name)) return null;
            var kind=property.Value.ValueKind;
            if(kind!=JsonValueKind.String && (kind!=JsonValueKind.Null || property.Name=="mode")) return null;
            var text=kind==JsonValueKind.Null?null:property.Value.GetString();
            switch(property.Name)
            {
                case "mode": mode=text; break;
                case "url": url=text; break;
                case "mailto": mailto=text; break;
                default: return null;
            }
        }
        return UnsubscribeRequest.TryCreate(mode,url,mailto);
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
                OutboxMessageFailure.AttachmentRejected=>"attachment_rejected",
                OutboxMessageFailure.MessageTooLarge=>"message_too_large",
                _=>throw new InvalidOperationException("Unsupported outbox failure.")
            },
            temporaryBounces=found.TemporaryBounces,hardBounces=found.HardBounces,
            transport=found.Transport is { } transport?TransportKinds.Name(transport):null,
            recipients=found.Recipients
        });
    }

    private static Task<IResult> EventsAsync(Guid id,HttpContext http,ApiKeyIngress ingress,
        OutboxStatusService status,PublicEmailRequestBudget budget,CancellationToken ct)=>
        budget.RunAsync(http,ct,token=>EventsCoreAsync(id,http,ingress,status,token),PublicEmailOperation.Status);

    private static async Task<IResult> EventsCoreAsync(Guid id,HttpContext http,ApiKeyIngress ingress,
        OutboxStatusService status,CancellationToken ct)
    {
        var admitted=await ingress.AuthenticateAsync(http,ct);
        if(admitted.Status!=ApiKeyIngressStatus.Authenticated || admitted.Identity is null)
            return IngressFailure(http,admitted.Status);
        // Parsed here: nothing of the request is looked at before admission.
        var after=0;
        var limit=OutboxStatusService.MaximumEvents;
        foreach(var (name,values) in http.Request.Query)
        {
            if(values.Count!=1 || !int.TryParse(values[0],NumberStyles.None,CultureInfo.InvariantCulture,out var number))
                return Results.BadRequest();
            if(name=="after") after=number;
            else if(name=="limit" && number is >=1 and <=OutboxStatusService.MaximumEvents) limit=number;
            else return Results.BadRequest();
        }
        var page=await status.ReadEventsAsync(admitted.Identity,id,after,limit,ct);
        if(page is null) return Results.NotFound();
        return Results.Ok(new
        {
            events=page.Events.Select(item=>JsonSerializer.Deserialize<JsonElement>(item.ToUtf8Json())).ToArray(),
            nextAfter=page.NextAfter
        });
    }
}
