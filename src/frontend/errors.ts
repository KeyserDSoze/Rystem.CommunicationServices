import { ApiFailure, ErrorCode } from "./api";
import { TextKey } from "./i18n";

const messages: Record<ErrorCode, TextKey> = {
  already_exists: "alreadyExists", conflict: "conflict", consent_required: "consentRequired", csrf_invalid: "csrfInvalid",
  content_check_unavailable: "errContentUnchecked", content_rejected: "errContentRejected",
  dns_account_credential: "dnsAccountCredential",
  dns_zone_not_assigned: "dnsZoneNotAssigned", dns_zone_unrelated: "dnsZoneUnrelated",
  dns_apply_blocked: "dnsApplyBlocked", dns_connection_unusable: "dnsConnectionUnusable",
  dns_plan_expired: "dnsPlanExpired", dns_not_reversible: "dnsNotReversible", dns_provider_unavailable: "dnsProviderUnavailable",
  direct_preflight_required: "directPreflightRequired", direct_unavailable: "directUnavailable",
  relay_address_not_allowed: "relayAddressNotAllowed",
  relay_host_invalid: "relayHostInvalid", relay_password_required: "relayPasswordRequired",
  relay_port_not_allowed: "relayPortNotAllowed", relay_required: "relayRequired",
  return_path_unavailable: "returnPathUnavailable", transport_not_allowed: "transportNotAllowed",
  dns_record_missing: "dnsRecordMissing", dns_unavailable: "dnsUnavailable",
  domain_not_allowed: "domainNotAllowed", domain_not_verified: "domainNotVerified", domain_unavailable: "domainUnavailable",
  feature_disabled: "featureDisabled", forbidden: "forbidden", invalid_credentials: "invalidCredentials",
  invalid_template: "invalidTemplate", invalid_template_variables: "invalidTemplateVariables",
  invalid_request: "invalid", last_administrator: "lastAdministrator", limit_reached: "limitReached",
  method_not_allowed: "invalid", mfa_invalid: "mfaInvalid", mfa_required: "mfaRequired", not_found: "notFound", password_rejected: "passwordRejected",
  request_too_large: "requestTooLarge", sender_address_invalid: "senderAddressInvalid", throttled: "throttled",
  mail_address_invalid: "mailAddressInvalid", mail_address_reserved: "mailAddressReserved", mail_domain_in_use: "mailDomainInUse",
  mail_host_missing: "mailHostMissing", mail_mailbox_held: "mailMailboxHeld", mail_mailbox_in_use: "mailMailboxInUse",
  mail_mx_not_ready: "mailMxNotReady", mail_notice_unavailable: "mailNoticeUnavailable",
  mail_user_without_mailbox: "mailUserWithoutMailbox", mail_postmaster_required: "mailPostmasterRequired",
  recipient_invalid: "testRecipientInvalid", recipient_suppressed: "testRecipientSuppressed",
  sending_limit_reached: "sendErrLimit", sending_paused: "sendErrPaused", too_many_recipients: "sendErrRecipients",
  service_archived: "serviceArchived", sender_domain_not_ready: "testSenderDomainNotReady", subscription_inactive: "subscriptionInactive", sender_not_ready: "testSenderNotReady", sending_on_hold: "testSendingOnHold", test_limit_reached: "testLimitShort",
  transport_not_configured: "testTransportNotConfigured",
  missing_template_variable: "tplMissingAny", invalid_template_variable: "tplInvalidAny", template_rendered_too_large: "tplTooLarge",
  template_rendered_empty: "tplEmpty", invalid_rendered_subject: "tplBadSubject", template_sender_not_allowed: "tplSenderNotAllowed",
  template_unavailable: "tplUnavailable", idempotency_conflict: "tplRequestReused",
  replay_quota_exceeded: "whReplayQuota", replay_running: "whReplayRunning", replay_too_large: "whReplayTooLarge", webhook_delivery_pending: "whDeliveryPending",
  webhook_inactive: "whInactive", webhook_url_not_allowed: "whUrlNotAllowed",
  unauthorized: "sessionEnded", unexpected: "unavailable", version_conflict: "versionConflict"
};
// Answers without a known code, for example from the edge. No response text is ever shown.
function byStatus(status: number): TextKey {
  // The edge refuses a burst without a code; it is over within seconds.
  if (status === 429) return "busyRetry";
  if (status === 403) return "forbidden";
  if (status === 404) return "notFound";
  if (status === 409) return "conflict";
  return status >= 400 && status < 500 ? "invalid" : "unavailable";
}
export function errorKey(failure: unknown): TextKey {
  if (!(failure instanceof ApiFailure)) return "unavailable";
  return failure.code ? messages[failure.code] : byStatus(failure.status);
}
