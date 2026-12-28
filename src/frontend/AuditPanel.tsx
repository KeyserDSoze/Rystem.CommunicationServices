import React,{useState} from "react";
import {Paragraph,YStack,XStack} from "tamagui";
import {Action,Card,Muted} from "./ui";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
const actions:Record<string,TextKey>={
 "organization.created":"auditOrganizationCreated","organization.renamed":"auditOrganizationRenamed",
 "organization.suspended":"auditOrganizationSuspended","organization.reactivated":"auditOrganizationReactivated",
 "service.created":"auditServiceCreated","service.renamed":"auditServiceRenamed","service.archived":"auditServiceArchived",
 "service.restored":"auditServiceRestored",
 "webhook.created":"auditWebhookCreated","webhook.updated":"auditWebhookUpdated","webhook.enabled":"auditWebhookEnabled",
 "webhook.disabled":"auditWebhookDisabled","webhook.deleted":"auditWebhookDeleted","webhook.tested":"auditWebhookTested",
 "webhook.secret_rotated":"auditWebhookSecret","webhook.redelivered":"auditWebhookRedelivered",
 "webhook.replayed":"auditWebhookReplayed","webhook.disabled_automatically":"auditWebhookDisabledByService",
 "administrator.bootstrapped":"auditAdminBootstrapped","administrator.password_changed":"auditPasswordChanged",
 "administrator.password_reset":"auditPasswordReset","administrator.recovered":"auditAdminRecovered",
 "administrator.mfa_enrolled":"auditMfaEnrolled","administrator.mfa_replaced":"auditMfaReplaced",
 "administrator.recovery_code_used":"auditRecoveryUsed","administrator.recovery_codes_regenerated":"auditRecoveryRegenerated",
 "administrator.created":"auditAdminCreated","administrator.disabled":"auditAdminDisabled","administrator.enabled":"auditAdminEnabled"
};
export function AuditPanel({session,language,busy,perform}:{
 session:api.Session;language:Language;busy:boolean;perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
}){
 const [items,setItems]=useState<api.AuditEvent[]|null>(null);
 const [limit,setLimit]=useState<50|100>(50);
 const [expanded,setExpanded]=useState<string|null>(null);
 const t=(key:TextKey)=>translate(language,key);
 const read=async(count:50|100)=>{setExpanded(null);setItems(null);setLimit(count);setItems(await api.listAudit(session.tenantId,count));};
 const load=(count:50|100)=>void perform(()=>read(count),true);
 useAutoLoad(busy,perform,()=>read(50));
 return <YStack gap="$3">
   <Muted>{t("auditFeedHelp")}</Muted>
   <XStack flexWrap="wrap" gap="$2"><Action disabled={busy} pressed={limit===50} onPress={()=>load(50)}>{t("auditLatest50")}</Action>
   <Action disabled={busy} pressed={limit===100} onPress={()=>load(100)}>{t("auditLatest100")}</Action></XStack>
   {items&&<Paragraph>{t("auditShowing")}: {items.length} / {limit}</Paragraph>}
   {items?.length===0&&<Paragraph>{t("noAudit")}</Paragraph>}
   {items?.map(x=><Card key={x.id} gap="$1">
     <Paragraph fontWeight="600">{Object.prototype.hasOwnProperty.call(actions,x.action)?t(actions[x.action]):x.action}</Paragraph>
     <Paragraph>{new Date(x.occurredAt).toLocaleString(language)}</Paragraph>
     <Action kind="quiet" disabled={busy} onPress={()=>setExpanded(old=>old===x.id?null:x.id)}>{t(expanded===x.id?"hideAuditDetails":"showAuditDetails")}</Action>
     {expanded===x.id&&<><Paragraph>{t("auditEventId")}: {x.id}</Paragraph>
       {x.actorAdministratorId===null?<Paragraph>{t("auditByService")}</Paragraph>:<>
       <Paragraph>{t("auditActorTenant")}: {x.actorTenantId}</Paragraph>
       <Paragraph>{t("auditActor")}: {x.actorAdministratorId}</Paragraph></>}
       {x.targetAdministratorId&&<Paragraph>{t("auditTarget")}: {x.targetAdministratorId}</Paragraph>}
       <Paragraph>{x.action}</Paragraph><Paragraph>{x.occurredAt}</Paragraph></>}
   </Card>)}
 </YStack>;
}
