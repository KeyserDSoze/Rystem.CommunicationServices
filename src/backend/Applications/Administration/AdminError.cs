using System.Globalization;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Stable refusal codes of the administration API. The body holds nothing else; the portal owns the wording.
/// The portal keeps the same closed list in api.ts.</summary>
public static class AdminError
{
    public const string AlreadyExists="already_exists";
    public const string Conflict="conflict";
    public const string ConsentRequired="consent_required";
    public const string CsrfInvalid="csrf_invalid";
    public const string DirectUnavailable="direct_unavailable";
    public const string DirectPreflightRequired="direct_preflight_required";
    public const string DnsApplyBlocked="dns_apply_blocked";
    public const string DnsConnectionUnusable="dns_connection_unusable";
    public const string DnsNotReversible="dns_not_reversible";
    public const string DnsAccountCredential="dns_account_credential";
    public const string DnsPlanExpired="dns_plan_expired";
    public const string DnsProviderUnavailable="dns_provider_unavailable";
    public const string DnsRecordMissing="dns_record_missing";
    public const string DnsUnavailable="dns_unavailable";
    public const string DnsZoneNotAssigned="dns_zone_not_assigned";
    public const string DnsZoneUnrelated="dns_zone_unrelated";
    public const string DomainNotAllowed="domain_not_allowed";
    public const string DomainNotVerified="domain_not_verified";
    public const string DomainUnavailable="domain_unavailable";
    public const string FeatureDisabled="feature_disabled";
    public const string Forbidden="forbidden";
    public const string IdempotencyConflict="idempotency_conflict";
    public const string InvalidCredentials="invalid_credentials";
    public const string InvalidRenderedSubject="invalid_rendered_subject";
    public const string InvalidRequest="invalid_request";
    public const string InvalidTemplate="invalid_template";
    public const string InvalidTemplateVariable="invalid_template_variable";
    public const string InvalidTemplateVariables="invalid_template_variables";
    public const string LastAdministrator="last_administrator";
    public const string LimitReached="limit_reached";
    public const string MailAddressInvalid="mail_address_invalid";
    public const string MailAddressReserved="mail_address_reserved";
    public const string MailDomainInUse="mail_domain_in_use";
    public const string MailHostMissing="mail_host_missing";
    public const string MailMailboxHeld="mail_mailbox_held";
    public const string MailMailboxInUse="mail_mailbox_in_use";
    public const string MailMxNotReady="mail_mx_not_ready";
    public const string MailUserWithoutMailbox="mail_user_without_mailbox";
    public const string MailNoticeUnavailable="mail_notice_unavailable";
    public const string MailPostmasterRequired="mail_postmaster_required";
    public const string MethodNotAllowed="method_not_allowed";
    public const string MfaInvalid="mfa_invalid";
    public const string MfaRequired="mfa_required";
    public const string MissingTemplateVariable="missing_template_variable";
    public const string NotFound="not_found";
    public const string PasswordRejected="password_rejected";
    public const string RecipientInvalid="recipient_invalid";
    public const string ContentCheckUnavailable="content_check_unavailable";
    public const string ContentRejected="content_rejected";
    public const string RecipientSuppressed="recipient_suppressed";
    public const string RelayAddressNotAllowed="relay_address_not_allowed";
    public const string RelayHostInvalid="relay_host_invalid";
    public const string RelayPasswordRequired="relay_password_required";
    public const string RelayPortNotAllowed="relay_port_not_allowed";
    public const string RelayRequired="relay_required";
    public const string ReplayQuotaExceeded="replay_quota_exceeded";
    public const string ReplayRunning="replay_running";
    public const string ReplayTooLarge="replay_too_large";
    public const string RequestTooLarge="request_too_large";
    public const string ReturnPathUnavailable="return_path_unavailable";
    public const string SenderAddressInvalid="sender_address_invalid";
    public const string SenderDomainNotReady="sender_domain_not_ready";
    public const string SenderNotReady="sender_not_ready";
    public const string SendingLimitReached="sending_limit_reached";
    public const string SendingOnHold="sending_on_hold";
    public const string SendingPaused="sending_paused";
    public const string ServiceArchived="service_archived";
    public const string SubscriptionInactive="subscription_inactive";
    public const string TemplateRenderedEmpty="template_rendered_empty";
    public const string TemplateRenderedTooLarge="template_rendered_too_large";
    public const string TemplateSenderNotAllowed="template_sender_not_allowed";
    public const string TemplateUnavailable="template_unavailable";
    public const string TestLimitReached="test_limit_reached";
    public const string Throttled="throttled";
    public const string TooManyRecipients="too_many_recipients";
    public const string TransportNotAllowed="transport_not_allowed";
    public const string TransportNotConfigured="transport_not_configured";
    public const string Unauthorized="unauthorized";
    public const string Unexpected="unexpected";
    public const string VersionConflict="version_conflict";
    public const string WebhookDeliveryPending="webhook_delivery_pending";
    public const string WebhookInactive="webhook_inactive";
    public const string WebhookUrlNotAllowed="webhook_url_not_allowed";

    public static IResult Result(int status,string code) => Results.Json(new Body(code),statusCode:status);

    /// <summary>A portal test refused by the organization's sending limits or pause (015).</summary>
    public static IResult SendingRefused(HttpContext http,SendingRefusal refusal)
    {
        if(refusal.Reason!=SendingRefusalReason.Limit)
            return Result(StatusCodes.Status409Conflict,
                refusal.Reason==SendingRefusalReason.Paused?SendingPaused:TooManyRecipients);
        http.Response.Headers.RetryAfter=refusal.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Result(StatusCodes.Status429TooManyRequests,SendingLimitReached);
    }

    public static IResult ContentUnchecked(HttpContext http)
    {
        http.Response.Headers.RetryAfter="60";
        return Result(StatusCodes.Status503ServiceUnavailable,ContentCheckUnavailable);
    }

    public static IResult TooManyRequests(HttpContext http)
    {
        http.Response.Headers.RetryAfter="60";
        return Result(StatusCodes.Status429TooManyRequests,Throttled);
    }

    /// <summary>Refusals decided by the framework (authentication, binding, routing) leave no body; code them by status.</summary>
    public static Task WriteDefaultAsync(HttpResponse response,CancellationToken ct) =>
        response.WriteAsJsonAsync(new Body(response.StatusCode switch
        {
            StatusCodes.Status401Unauthorized=>Unauthorized,
            StatusCodes.Status403Forbidden=>Forbidden,
            StatusCodes.Status404NotFound=>NotFound,
            StatusCodes.Status405MethodNotAllowed=>MethodNotAllowed,
            StatusCodes.Status409Conflict=>Conflict,
            StatusCodes.Status413PayloadTooLarge=>RequestTooLarge,
            StatusCodes.Status429TooManyRequests=>Throttled,
            >=StatusCodes.Status500InternalServerError=>Unexpected,
            _=>InvalidRequest
        }),ct);

    public sealed record Body(string Code);
}
