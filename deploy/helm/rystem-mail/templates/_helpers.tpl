{{/* Database capability -> role. The same table as infra/azure/aks and deploy/database/roles. */}}
{{- define "rystem.capabilities" -}}
Postgres: rystem_auth
PostgresTenant: rystem_tenant
PostgresApiKeyIngress: rystem_api_key_ingress
PostgresApiKeyAuthentication: rystem_api_key_auth
PostgresApiKeySendAuthorization: rystem_api_key_send
PostgresEmailOutbox: rystem_outbox_enqueue
PostgresOutboxStatus: rystem_outbox_status
PostgresDnsWorker: rystem_dns_worker
PostgresOutboxRetention: rystem_outbox_retention
PostgresOutboxWorker: rystem_outbox_worker
PostgresDkimSigning: rystem_signing
PostgresFeedbackCorrelation: rystem_feedback_correlation
PostgresRecipientBounce: rystem_bounce_feedback
PostgresDnsProvisioning: rystem_dns_provisioning
PostgresMx: rystem_mx
PostgresDelivery: rystem_delivery
PostgresMailAccess: rystem_mail_access
PostgresMailAuth: rystem_mail_auth
PostgresMailSubmit: rystem_mail_submit
PostgresMailMaintenance: rystem_mail_maintenance
PostgresMailUser: rystem_mail_user
PostgresMarketplace: rystem_marketplace
PostgresWebhookDispatch: rystem_webhook_dispatch
PostgresEmailUpload: rystem_email_upload
PostgresContentRetention: rystem_content_retention
{{- end }}

{{- define "rystem.image" -}}
{{- $image := index .root.Values.images .name -}}
{{- if not (regexMatch "^sha256:[0-9a-f]{64}$" (toString $image.digest)) -}}
{{- fail (printf "images.%s.digest must be the sha256 digest of the image" .name) -}}
{{- end -}}
{{- printf "%s/%s@%s" (required "images.registry is required" .root.Values.images.registry) $image.repository $image.digest -}}
{{- end }}

{{- define "rystem.host" -}}
{{- required (printf "hostnames.%s is required" .name) (index .root.Values.hostnames .name) -}}
{{- end }}

{{- define "rystem.connection" -}}
{{- $db := .root.Values.database -}}
Host={{ required "database.host is required" $db.host }};Database={{ $db.name }};Username={{ .role }};Search Path=rystem;SSL Mode=VerifyFull
{{- end }}

{{/* Settings every .NET process of Azure needs. */}}
{{- define "rystem.production" -}}
ASPNETCORE_ENVIRONMENT: Production
DOTNET_ENVIRONMENT: Production
AzureIdentity__Mode: WorkloadIdentity
DatabaseAuthentication__Mode: AzureManagedIdentity
{{- end }}

{{/* Every workload that is switched on, with everything its pod needs. */}}
{{- define "rystem.model" -}}
{{- $v := .Values -}}
{{- $mail := $v.mail.enabled -}}
{{- $direct := and $mail $v.mail.directDelivery -}}
{{- /* Selling through the Licensing Hub (013): each role gets only its own settings, secrets and connection. */ -}}
{{- $market := $v.marketplace.enabled -}}
{{- /* Webhooks to customers (003): the portal encrypts signing secrets, one worker reads them and sends. */ -}}
{{- $webhooks := $v.webhooks.enabled -}}
{{- $refused := join "," (sortAlpha (uniq (compact (concat (values $v.hostnames) $v.webhooks.refusedDestinations)))) -}}
{{- $azure := $v.azure -}}
{{- $ids := $azure.identities -}}
{{- $root := . -}}
{{- /* Files sent with the public API (001): content storage and the scanner, with mail or without. */ -}}
{{- $attach := $v.attachments.enabled -}}
{{- $accept := toString (and $attach $v.attachments.accept) -}}
{{- /* Where content is, what is needed to read and write it, and what mail is given of it. */ -}}
{{- $store := dict -}}
{{- $encrypted := dict -}}
{{- $key := dict -}}
{{- $content := dict -}}
{{- $contentSecret := dict -}}
{{- if or $mail $attach -}}
{{- $store = dict "ContentStorage__Mode" "AzureManagedIdentity" "ContentStorage__Azure__ContainerUri" (printf "https://%s.blob.core.windows.net/%s" $azure.storageAccount $azure.contentContainer) "ContentStorage__Azure__ManagedIdentityClientId" $ids.content -}}
{{- $encrypted = merge (dict "ContentStorage__Encryption__ActiveKeyId" "k1") (deepCopy $store) -}}
{{- $key = dict "ContentStorage__Encryption__Keys__k1" "content-encryption-key" -}}
{{- end -}}
{{- if $mail }}{{ $content = $encrypted }}{{ $contentSecret = $key }}{{ end -}}
{{- $scanner := dict "ContentScanner__Clamd__Host" "clamav" -}}
{{- /* What a sender of queued messages needs for the files: it spools large messages on its own disk. The size is that
       of the volume, which the process cannot read. */ -}}
{{- $sending := merge (dict "EmailOutbox__SpoolDirectory" "/spool" "EmailOutbox__SpoolSizeMiB" "2048") (deepCopy $encrypted) (deepCopy $scanner) -}}
{{- $tls := dict "BackendTls__PfxBase64" "backend-pfx" "BackendTls__Password" "backend-pfx-password" -}}
{{- $edgeEnv := dict "ASPNETCORE_HTTP_PORTS" "" "BackendTls__Mode" "ExplicitPfx" "BackendTls__Host" "application.internal" -}}
{{- $templates := dict -}}
{{- if $v.features.emailTemplates }}{{ $templates = dict "EmailTemplates__Enabled" "true" }}{{ end -}}
{{- /* The pods that accept mail are the only ones that judge its content. */ -}}
{{- $filter := dict -}}
{{- $filterSecrets := dict -}}
{{- if $v.contentFilter.enabled -}}
{{- $filter = dict "ContentFilter__Rspamd__Url" (default "http://rspamd:11333" $v.contentFilter.url) "ContentFilter__Rspamd__TimeoutSeconds" (toString $v.contentFilter.timeoutSeconds) "ContentFilter__RefuseWhenUnavailable" (toString $v.contentFilter.refuseWhenUnavailable) -}}
{{- with $v.contentFilter.secretHeader -}}
{{- if .name -}}
{{- $_ := set $filter "ContentFilter__Rspamd__SecretHeader__Name" .name -}}
{{- $_ := set $filterSecrets "ContentFilter__Rspamd__SecretHeader__Value" (dict "name" .secret "key" .key) -}}
{{- end -}}
{{- end -}}
{{- end -}}
{{- $model := dict -}}

{{- /* Portal (administration). */ -}}
{{- $capabilities := list "Postgres" "PostgresTenant" -}}
{{- if $v.features.dnsProviders }}{{ $capabilities = append $capabilities "PostgresDnsProvisioning" }}{{ end -}}
{{- if $mail }}{{ $capabilities = append $capabilities "PostgresMailMaintenance" }}{{ end -}}
{{- $env := dict "Administration__TrustedProxyAddress" "127.0.0.1" "EmailDkim__Enabled" "true" "EmailDkim__WrappingKeyId" "azure-1" "EmailDelivery__CredentialKeyId" "azure-1" "Portal__PublicApiBaseUrl" (printf "https://%s" (include "rystem.host" (dict "root" $root "name" "api"))) "DataProtection__Mode" "AzureBlobKeyVault" "DataProtection__ApplicationName" "rystem-communication-services" "DataProtection__VerifyOnStartup" "true" "DataProtection__Azure__Account" $azure.storageAccount "DataProtection__Azure__Container" $azure.dataProtectionContainer "DataProtection__Azure__VaultName" $azure.keyVaultName "DataProtection__Azure__KeyName" "data-protection" "DataProtection__Azure__KeyVersion" $azure.dataProtectionKeyVersion "DataProtection__Azure__ManagedIdentityClientId" $ids.keyring -}}
{{- $env = merge $env (deepCopy $edgeEnv) (deepCopy $templates) (deepCopy $content) (deepCopy $filter) -}}
{{- if $v.features.spfInclude }}{{ $_ := set $env "MailPlatform__SpfInclude" $v.features.spfInclude }}{{ end -}}
{{- if $attach }}{{ $env = merge $env (dict "EmailAttachments__Enabled" $accept) (deepCopy $scanner) }}{{ end -}}
{{- if $mail -}}
{{- $env = merge $env (dict "Mail__Enabled" "true" "Mail__MaintenanceEnabled" "true" "MailPlatform__MxHostName" (include "rystem.host" (dict "root" $root "name" "mx")) "MailPlatform__ImapHostName" (include "rystem.host" (dict "root" $root "name" "imap")) "MailPlatform__SubmissionHostName" (include "rystem.host" (dict "root" $root "name" "submission")) "MailUser__PublicUrl" (printf "https://%s" (include "rystem.host" (dict "root" $root "name" "user")))) -}}
{{- end -}}
{{- $switches := dict "azure_dns" "EmailDns__Provisioning__AzureDns__Enabled" "cloudflare" "EmailDns__Provisioning__Cloudflare__Enabled" "route53" "EmailDns__Provisioning__Route53__Enabled" "google_cloud_dns" "EmailDns__Provisioning__GoogleCloudDns__Enabled" -}}
{{- $secretEnv := merge (dict "EmailDkim__WrappingKeyBase64" "dkim-wrapping-key" "EmailDelivery__CredentialKey" "relay-credential-key") (deepCopy $tls) (deepCopy $contentSecret) -}}
{{- if $v.features.dnsProviders -}}
{{- range $v.features.dnsProviders }}{{ $_ := set $env (required (printf "features.dnsProviders: unknown provider %s" .) (index $switches .)) "true" }}{{ end -}}
{{- $_ := set $env "EmailDns__Provisioning__Enabled" "true" -}}
{{- $_ := set $env "EmailDns__Provisioning__WrappingKeyId" "azure-1" -}}
{{- if $ids.dns }}{{ $_ := set $env "EmailDns__Provisioning__AzureDns__ManagedIdentityClientId" $ids.dns }}{{ end -}}
{{- $_ := set $secretEnv "EmailDns__Provisioning__WrappingKeyBase64" "dns-credential-key" -}}
{{- end -}}
{{- if $market -}}
{{- $_ := set $env "Marketplace__Enabled" "true" -}}
{{- $_ := set $env "Marketplace__PortalUrl" (printf "https://%s" (include "rystem.host" (dict "root" $root "name" "portal"))) -}}
{{- $_ := set $env "Marketplace__Entra__ClientId" (required "marketplace.entraClientId is required" $v.marketplace.entraClientId) -}}
{{- $_ := set $secretEnv "Marketplace__Entra__ClientSecret" "marketplace-entra-client-secret" -}}
{{- $_ := set $env "Marketplace__Tags__Email" $v.marketplace.emailTag -}}
{{- end -}}
{{- if $webhooks -}}
{{- $_ := set $env "MailEvents__WebhooksEnabled" "true" -}}
{{- $_ := set $env "MailEvents__SecretKeyId" "azure-1" -}}
{{- $_ := set $env "MailEvents__RefusedDestinations" $refused -}}
{{- $_ := set $secretEnv "MailEvents__SecretKey" "webhook-secret-key" -}}
{{- end -}}
{{- $_ := set $model "portal" (dict "image" "application" "profile" "Administration" "capabilities" $capabilities "env" $env "secretEnv" $secretEnv "secretFiles" (dict "backend-ca" "backend-ca") "reader" $ids.secrets.portal "edge" "portalEdge" "unbound" true "secretRefs" $filterSecrets) -}}

{{- /* Public sending API. */ -}}
{{- $env = merge (dict "EmailPublicApi__Enabled" "true" "EmailPublicApi__TrustedProxyAddress" "127.0.0.1") (deepCopy $edgeEnv) (deepCopy $templates) (deepCopy $filter) -}}
{{- $capabilities = list "Postgres" "PostgresTenant" "PostgresApiKeyIngress" "PostgresApiKeyAuthentication" "PostgresApiKeySendAuthorization" "PostgresEmailOutbox" "PostgresOutboxStatus" -}}
{{- $secretEnv = deepCopy $tls -}}
{{- if $market -}}
{{- $capabilities = append $capabilities "PostgresMarketplace" -}}
{{- $_ := set $env "Marketplace__Enabled" "true" -}}
{{- $_ := set $env "Marketplace__WebhookKeyHeader" $v.marketplace.webhookKeyHeader -}}
{{- $_ := set $secretEnv "Marketplace__WebhookKey" "marketplace-webhook-key" -}}
{{- $_ := set $secretEnv "Marketplace__SigningSecret" "marketplace-signing-secret" -}}
{{- end -}}
{{- if $attach -}}
{{- $env = merge $env (dict "EmailAttachments__Enabled" $accept) (deepCopy $encrypted) (deepCopy $scanner) -}}
{{- $capabilities = append $capabilities "PostgresEmailUpload" -}}
{{- $secretEnv = merge $secretEnv (deepCopy $key) -}}
{{- end -}}
{{- $_ := set $model "api" (dict "image" "application" "profile" "EmailApi" "capabilities" $capabilities "env" $env "secretEnv" $secretEnv "secretFiles" (dict "backend-ca" "backend-ca") "reader" $ids.secrets.api "edge" "apiEdge" "secretRefs" $filterSecrets) -}}

{{- /* Settings page of mail users. */ -}}
{{- if $mail -}}
{{- $env = merge (dict "Administration__Enabled" "false" "MailUser__Enabled" "true" "MailUser__PublicUrl" (printf "https://%s" (include "rystem.host" (dict "root" $root "name" "user"))) "MailUser__TrustedProxyAddress" "127.0.0.1" "MailPlatform__ImapHostName" (include "rystem.host" (dict "root" $root "name" "imap")) "MailPlatform__SubmissionHostName" (include "rystem.host" (dict "root" $root "name" "submission"))) (deepCopy $edgeEnv) (deepCopy $content) -}}
{{- $_ := set $model "user" (dict "image" "application" "profile" "MailUser" "capabilities" (list "PostgresMailUser") "env" $env "secretEnv" (merge (deepCopy $tls) (deepCopy $contentSecret)) "secretFiles" (dict "backend-ca" "backend-ca") "reader" $ids.secrets.user "edge" "portalEdge") -}}
{{- end -}}

{{- /* Workers. */ -}}
{{- $env = merge (dict "EmailOutbox__DispatchEnabled" "true" "EmailDkim__Enabled" "true" "EmailDkim__WrappingKeyId" "azure-1" "EmailDelivery__CredentialKeyId" "azure-1" "Scaling__MetricsEnabled" "true") (deepCopy $content) -}}
{{- $capabilities = list "Postgres" "PostgresTenant" "PostgresOutboxWorker" "PostgresDkimSigning" -}}
{{- $secretEnv = merge (dict "EmailDkim__WrappingKeyBase64" "dkim-wrapping-key" "EmailDelivery__CredentialKey" "relay-credential-key") (deepCopy $contentSecret) -}}
{{- if $market -}}
{{- $capabilities = append $capabilities "PostgresMarketplace" -}}
{{- $_ := set $env "Marketplace__Enabled" "true" -}}
{{- $_ := set $env "Marketplace__HubUrl" (required "marketplace.hubUrl is required" $v.marketplace.hubUrl) -}}
{{- $_ := set $secretEnv "Marketplace__HubApiKey" "marketplace-hub-api-key" -}}
{{- $_ := set $env "Marketplace__Tags__Email" $v.marketplace.emailTag -}}
{{- end -}}
{{- if $attach -}}
{{- $env = merge $env (deepCopy $sending) -}}
{{- $secretEnv = merge $secretEnv (deepCopy $key) -}}
{{- end -}}
{{- $_ := set $model "dispatch" (dict "image" "application" "profile" "Dispatch" "capabilities" $capabilities "env" $env "secretEnv" $secretEnv "secretFiles" (dict) "reader" $ids.secrets.dispatch "drain" 120 "metricsPort" 8080 "spool" $attach) -}}
{{- $_ := set $model "dns" (dict "image" "application" "profile" "DnsRefresh" "capabilities" (list "Postgres" "PostgresTenant" "PostgresDnsWorker") "env" (dict "EmailDns__RefreshEnabled" "true" "EmailDns__RefreshDkim" "true") "secretEnv" (dict) "secretFiles" (dict) "unbound" true) -}}
{{- $env = dict "EmailOutbox__RetentionEnabled" "true" -}}
{{- $capabilities = list "Postgres" "PostgresTenant" "PostgresOutboxRetention" -}}
{{- if $attach -}}
{{- $env = merge $env (deepCopy $store) -}}
{{- $capabilities = append $capabilities "PostgresContentRetention" -}}
{{- end -}}
{{- $_ := set $model "retention" (dict "image" "application" "profile" "Retention" "capabilities" $capabilities "env" $env "secretEnv" (dict) "secretFiles" (dict)) -}}

{{- if $webhooks -}}
{{- $_ := set $model "webhooks" (dict "image" "application" "profile" "Webhooks" "capabilities" (list "Postgres" "PostgresTenant" "PostgresWebhookDispatch") "env" (dict "MailEvents__WebhookDispatchEnabled" "true" "MailEvents__SecretKeyId" "azure-1" "MailEvents__RefusedDestinations" $refused "Scaling__MetricsEnabled" "true") "secretEnv" (dict "MailEvents__SecretKey" "webhook-secret-key") "secretFiles" (dict) "reader" $ids.secrets.webhooks "metricsPort" 8080 "backlogMetric" "rystem_webhook_backlog") -}}
{{- end -}}

{{- /* Mail hosts. */ -}}
{{- if $mail -}}
{{- $listeners := dict "mx" (dict "usage" "Mx" "capabilities" (list "PostgresMx" "PostgresMx") "drain" 120 "ports" (list (dict "name" "smtp" "port" 25 "target" 2525))) "imap" (dict "usage" "Imap" "capabilities" (list "PostgresMailAuth" "PostgresMailAccess") "drain" 30 "ports" (list (dict "name" "imaps" "port" 993 "target" 9930))) "submission" (dict "usage" "Submission" "capabilities" (list "PostgresMailAuth" "PostgresMailSubmit") "drain" 30 "ports" (list (dict "name" "submissions" "port" 465 "target" 4650) (dict "name" "submission" "port" 587 "target" 5870))) -}}
{{- range $role, $listener := $listeners -}}
{{- $usage := $listener.usage -}}
{{- $host := include "rystem.host" (dict "root" $root "name" $role) -}}
{{- $env := merge (dict "MailHost__Role" $role "ASPNETCORE_HTTP_PORTS" "" "Scaling__MetricsEnabled" "true" (printf "%s__Enabled" $usage) "true" (printf "%s__BufferDirectory" $usage) "/buffer" (printf "MailPlatform__%sHostName" $usage) $host "ContentScanner__Clamd__Host" "clamav" "Certificates__Enabled" "true" "Certificates__Hosts__0__HostName" $host "Certificates__Hosts__0__Usages" $usage "Certificates__Hosts__0__DefaultFor" $usage "Certificates__Hosts__0__CertificatePath" "/certificates/tls.crt" "Certificates__Hosts__0__KeyPath" "/certificates/tls.key") (deepCopy $content) -}}
{{- if eq $role "mx" }}{{ $_ := set $env "Mx__Mode" "Full" }}{{ end -}}
{{- $secretRefs := dict -}}
{{- if eq $role "submission" }}{{ $env = merge $env (deepCopy $filter) }}{{ $secretRefs = $filterSecrets }}{{ end -}}
{{- /* mx opens two pools of the same capability (docs/scaling.md); imap also listens for notifications. */ -}}
{{- $_ := set $model $role (dict "image" "mailhost" "capabilities" (uniq $listener.capabilities) "pools" (len $listener.capabilities) "extraConnections" (ternary 1 0 (eq $role "imap")) "env" $env "secretEnv" (deepCopy $contentSecret) "secretFiles" (dict) "reader" $ids.secrets.mail "unbound" (eq $role "mx") "drain" $listener.drain "metricsPort" 8081 "ports" $listener.ports "mailHost" true "secretRefs" $secretRefs) -}}
{{- end -}}
{{- if $direct -}}
{{- $env := merge (dict "MailHost__Role" "delivery" "ASPNETCORE_URLS" "http://0.0.0.0:8081" "Scaling__MetricsEnabled" "true" "EmailDelivery__Enabled" "true" "EmailDelivery__Kinds" "direct" "EmailDelivery__TranslatedEgress" "true" "EmailDelivery__EgressCheckUrl" (required "mail.egressCheckUrl is required for direct delivery" $v.mail.egressCheckUrl) "EmailDkim__Enabled" "true" "EmailDkim__WrappingKeyId" "azure-1") (deepCopy $content) -}}
{{- if $attach }}{{ $env = merge $env (deepCopy $sending) }}{{ end -}}
{{- $_ := set $model "delivery" (dict "image" "mailhost" "capabilities" (list "PostgresDelivery" "PostgresDkimSigning") "env" $env "secretEnv" (merge (dict "EmailDkim__WrappingKeyBase64" "dkim-wrapping-key") (deepCopy $contentSecret)) "secretFiles" (dict) "reader" $ids.secrets.delivery "unbound" true "drain" 120 "metricsPort" 8081 "mailHost" true "spool" $attach) -}}
{{- end -}}
{{- end -}}
{{- toYaml $model -}}
{{- end }}

{{/* Connections each workload may hold at its highest replica count, plus one replica during an update. */}}
{{- define "rystem.budget" -}}
{{- $v := .Values -}}
{{- $budget := dict -}}
{{- range $name, $workload := include "rystem.model" . | fromYaml -}}
{{- $service := index $v.services $name -}}
{{- $replicas := int (ternary $service.maxReplicas $service.minReplicas $service.autoscaling) -}}
{{- $pools := int (default (len $workload.capabilities) $workload.pools) -}}
{{- $each := add (mul $pools (int $v.database.poolSize)) (int (default 0 $workload.extraConnections)) -}}
{{- $_ := set $budget $name (mul (add $replicas 1) $each) -}}
{{- end -}}
{{- /* The database jobs run one after the other. */ -}}
{{- $_ := set $budget "jobs" 3 -}}
{{- toYaml $budget -}}
{{- end }}

{{- define "rystem.podSecurity" -}}
runAsNonRoot: true
seccompProfile:
  type: RuntimeDefault
fsGroup: {{ .group }}
{{- end }}

{{- define "rystem.containerSecurity" -}}
allowPrivilegeEscalation: false
capabilities:
  drop: [ALL]
readOnlyRootFilesystem: true
runAsUser: {{ . }}
{{- end }}

{{/* The init container that reads the secrets of one workload from Key Vault into memory. */}}
{{- define "rystem.secretReader" -}}
- name: secrets
  image: {{ include "rystem.image" (dict "root" .root "name" "tools") }}
  command: ["python", "/pod_secrets.py"]
  env:
    - name: VAULT_URI
      value: {{ required "azure.keyVaultUri is required" .root.Values.azure.keyVaultUri | quote }}
    - name: AZURE_CLIENT_ID
      value: {{ .client | quote }}
    - name: SECRETS
      value: {{ dict "env" .env "files" .files | toJson | quote }}
    {{- with .root.Values.global.extraEnv }}
    {{- toYaml . | nindent 4 }}
    {{- end }}
  volumeMounts:
    - {name: secrets, mountPath: /run/secrets}
    - {name: tmp, mountPath: /tmp}
    {{- with .root.Values.global.extraVolumeMounts }}
    {{- toYaml . | nindent 4 }}
    {{- end }}
  securityContext:
    {{- include "rystem.containerSecurity" 1654 | nindent 4 }}
  resources:
    {{- toYaml .root.Values.resources.job | nindent 4 }}
{{- end }}
