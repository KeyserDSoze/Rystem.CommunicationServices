import React, { useState } from "react";
import { Paragraph, YStack, XStack } from "tamagui";
import {AdminField} from "./AdminField";
import {DkimPanel} from "./DkimPanel";
import {DomainDiagnosticsPanel} from "./DomainDiagnosticsPanel";
import {DomainSetupPanel} from "./DomainSetupPanel";
import type {Section} from "./PortalNavigation";
import {useAutoLoad} from "./useAutoLoad";
import * as api from "./api";
import {CopyField} from "./CopyField";
import { Language, translate } from "./i18n";
import {ServiceLabel,useNewService,useServices} from "./services";
import {Action,Actions,Card,Muted,Subtitle,useColors} from "./ui";

export function DomainPanel({language,dark,busy,perform,onSelect}:{
  language:Language; dark:boolean; busy:boolean;
  perform:(action:()=>Promise<void>,authenticated?:boolean)=>Promise<void>;
  onSelect:(section:Section)=>void;
}) {
  const [items,setItems]=useState<api.Domain[]>([]);
  const [loaded,setLoaded]=useState(false);
  const [name,setName]=useState("");
  const [revision,setRevision]=useState(0);
  const [setup,setSetup]=useState<string|null>(null);
  const [advanced,setAdvanced]=useState<string[]>([]);
  const t=(key:Parameters<typeof translate>[1])=>translate(language,key);
  const c=useColors();
  const services=useServices(language),target=useNewService(language,busy);
  const reload=async()=>{setRevision(v=>v+1);setItems(await api.listDomains(services.filter));setLoaded(true);};
  const action=(work:()=>Promise<void>)=>void perform(async()=>{await work();await reload();},true);
  useAutoLoad(busy,perform,reload);
  const configured=items.find(item=>item.id===setup);
  if(configured)return <DomainSetupPanel key={configured.id} domain={configured} language={language} dark={dark} busy={busy}
    perform={perform} onSelect={onSelect} onBack={()=>{setSetup(null);action(async()=>{});}}/>;
  return <YStack gap="$3">
    <Action disabled={busy} onPress={()=>void perform(reload,true)}>{t("loadDomains")}</Action>
    <Card>
      <Subtitle>{t("addDomain")}</Subtitle>
      <AdminField label={t("domainName")} value={name} onChange={setName} dark={dark} busy={busy} maxLength={253}/>
      {target.form}
      <Action kind="primary" disabled={busy||!name.trim()||!target.ready} onPress={()=>action(async()=>{await api.registerDomain(name.trim(),target.id);setName("");})}>{t("registerDomain")}</Action>
    </Card>
    {loaded&&items.length===0&&<Paragraph>{t("noDomains")}</Paragraph>}
    {items.map(item=>{
      const open=advanced.includes(item.id);
      const enable=(enabled:boolean)=><Action disabled={busy} onPress={()=>action(()=>api.enableDomain(item.id,enabled))}>{t(enabled?"enable":"disable")}</Action>;
      const section={gap:"$2",borderTopWidth:1,borderColor:c.border as never,paddingTop:"$3"} as const;
      return <Card key={item.id} testID={"domain-"+item.id}>
        <XStack flexWrap="wrap" justifyContent="space-between" alignItems="flex-start" gap="$3">
          <YStack flexShrink={1} gap="$1">
            <Paragraph fontSize={18} lineHeight={26} fontWeight="700" style={{wordBreak:"break-all"}}>{item.name}</Paragraph>
            <Paragraph fontSize={14} fontWeight="600" color={(item.verified&&item.enabled?c.good:c.warn) as never}>{t(item.verified?"verified":"notVerified")} · {t(item.enabled?"enabled":"disabled")}</Paragraph>
            <ServiceLabel language={language} id={item.serviceId}/>
            {item.verifiedUntil&&<Muted>{t(Date.parse(item.verifiedUntil)>Date.now()?"proofUntil":"proofExpired")}: {new Date(item.verifiedUntil).toLocaleString(language)}</Muted>}
          </YStack>
          <Actions>
            <Action kind="primary" disabled={busy} onPress={()=>setSetup(item.id)}>{t("setupOpen")}</Action>
            {!item.enabled&&enable(true)}
          </Actions>
        </XStack>
        <Action kind="quiet" expanded={open} label={t("advanced")+": "+item.name}
          onPress={()=>setAdvanced(current=>open?current.filter(x=>x!==item.id):[...current,item.id])}>{t("advanced")}</Action>
        {open&&<>
          <YStack {...section}>
            <Paragraph fontSize={14} fontWeight="700">{t("manualVerification")}</Paragraph>
            <Muted>{t("txtHelp")}</Muted>
            <CopyField language={language} label={t("txtRecordName")} value={item.txtName} block/>
            <CopyField language={language} label={t("txtRecordValue")} value={item.txtValue} block/>
            <Action disabled={busy||!item.enabled} onPress={()=>action(()=>api.verifyDomain(item.id))}>{t("verifyDomain")}</Action>
          </YStack>
          <YStack {...section}>
            <DomainDiagnosticsPanel key={"diagnostics-"+item.id+"-"+revision} domain={item} language={language} busy={busy} perform={perform}/>
          </YStack>
          <YStack {...section}>
            <DkimPanel key={"dkim-"+item.id+"-"+revision} domain={item} language={language} busy={busy} perform={perform}/>
          </YStack>
          <YStack {...section}>
            <CopyField language={language} label={t("domainId")} value={item.id}/>
            {item.enabled&&enable(false)}
          </YStack>
        </>}
      </Card>;
    })}
  </YStack>;
}
