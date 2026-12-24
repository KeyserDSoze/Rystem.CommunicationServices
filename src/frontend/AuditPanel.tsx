import React,{useState} from "react";
import {Button,H2,Paragraph,YStack,XStack} from "tamagui";
import * as api from "./api";
import {Language,TextKey,translate} from "./i18n";
const actions:Record<string,TextKey>={
 "organization.created":"auditOrganizationCreated","organization.renamed":"auditOrganizationRenamed",
 "organization.suspended":"auditOrganizationSuspended","organization.reactivated":"auditOrganizationReactivated",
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
 const load=(count:50|100)=>void perform(async()=>{setExpanded(null);setItems(null);setLimit(count);setItems(await api.listAudit(session.tenantId,count));},true);
 return <YStack gap="$3">
   <H2 size="$6">{t("auditFeed")}</H2>
   <Paragraph>{t("auditFeedHelp")}</Paragraph>
   <XStack flexWrap="wrap" gap="$2"><Button disabled={busy} onPress={()=>load(50)}>{t("auditLatest50")}</Button>
   <Button disabled={busy} onPress={()=>load(100)}>{t("auditLatest100")}</Button></XStack>
   {items&&<Paragraph>{t("auditShowing")}: {items.length} / {limit}</Paragraph>}
   {items?.length===0&&<Paragraph>{t("noAudit")}</Paragraph>}
   {items?.map(x=><YStack key={x.id} gap="$2" borderWidth={1} borderColor="$borderColor" padding="$3" borderRadius="$4">
     <Paragraph fontWeight="600">{Object.prototype.hasOwnProperty.call(actions,x.action)?t(actions[x.action]):x.action}</Paragraph>
     <Paragraph>{new Date(x.occurredAt).toLocaleString(language)}</Paragraph>
     <Button disabled={busy} onPress={()=>setExpanded(old=>old===x.id?null:x.id)}>{t(expanded===x.id?"hideAuditDetails":"showAuditDetails")}</Button>
     {expanded===x.id&&<><Paragraph>{t("auditEventId")}: {x.id}</Paragraph><Paragraph>{t("auditActorTenant")}: {x.actorTenantId}</Paragraph>
       <Paragraph>{t("auditActor")}: {x.actorAdministratorId}</Paragraph>
       {x.targetAdministratorId&&<Paragraph>{t("auditTarget")}: {x.targetAdministratorId}</Paragraph>}
       <Paragraph>{x.action}</Paragraph><Paragraph>{x.occurredAt}</Paragraph></>}
   </YStack>)}
 </YStack>;
}
